using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BODA.CMS.Core.Telemetry;

namespace BODA.CMS.Drivers.Simulated
{
    /// <summary>
    /// 가상 로봇 드라이버 — 하드웨어 없이 파이프라인·UI를 구동하기 위한 합성 텔레메트리.
    /// 계약 준수 시연을 겸한다: 코어·UI 수정 없이 카탈로그 등록만으로 새 "벤더"가 붙는다.
    ///
    /// 합성 모델: 축별 사인파 조그(주기 ~10초) + 자세 의존 모델 토크 + 노이즈.
    /// deep=false 프로필은 범용 채널을 모사(위치 정규화 + 온도/전류는 VendorRaw 원시값),
    /// deep=true 프로필은 네이티브 채널을 모사(토크센서·전류·온도 정규화 제공).
    /// </summary>
    public sealed class SimulatedRobotSource : IRobotTelemetrySource
    {
        private const int Axes = 6;
        // UR 영점 규약(q=0 수평 뻗음)으로 출력 — 3D 뷰가 'sim' 을 UR 규약으로 해석한다.
        // 홈은 전형적 작업 자세, 진폭은 실기 범위 안(자기관통 없음)이라 뷰 쪽 클램프가 필요 없다.
        private static readonly float[] HomeDeg = { 0f, -100f, 80f, -70f, 90f, 0f };
        private static readonly float[] AmplitudeDeg = { 40f, 15f, 20f, 20f, 15f, 45f };

        private const int FaultAxis = 2;               // J3
        private const double FaultRampSeconds = 20;    // 결함 도달까지 램프
        private const double FaultTorqueGain = 0.35;   // 토크/전류 +35%
        private const double FaultTempRiseC = 6;       // 온도 +6℃

        /// <summary>
        /// 자세 의존 중력 부하의 최대 크기(Nm) — 두산 H2017(가반하중 20kg·도달 1.7m)급 어깨·팔꿈치 부하 수준.
        /// CBM 의 신호별 σ 하한(외란 1.0 Nm 등)은 실기 기준이라, 예전 값 25 Nm 에서는 +35% 결함이 1~3 Nm 에 그쳐
        /// 하한에 묻혀 검출되지 않았다(v0.7.9 이후 데모 회귀). 실기 규모로 맞춰 데모가 실제 감도와 같은 조건이 되게 한다.
        /// </summary>
        private const double GravityScaleNm = 100.0;
        /// <summary>전류 = |부하| / 토크상수(Nm/A) + 무부하 전류 — 100 Nm 에서 약 6.7 A.</summary>
        private const double TorquePerAmp = 15.0;

        private readonly bool _deep;
        private readonly int _intervalMs;
        private readonly double? _faultStartSeconds;
        private readonly Random _rng = new(42);
        private CancellationTokenSource? _cts;
        private Task? _loop;

        /// <param name="faultStartSeconds">
        /// 지정 시 연결 후 이 시점부터 J3에 점진 결함 주입(토크/전류 +35%, 온도 +6℃, 20초 램프) —
        /// CBM 알림 파이프라인 검증용.
        /// </param>
        public SimulatedRobotSource(string channelId, string displayName, double rateHz, bool deep, double? faultStartSeconds = null)
        {
            _deep = deep;
            _faultStartSeconds = faultStartSeconds;
            _intervalMs = Math.Max(1, (int)Math.Round(1000.0 / rateHz));
            Capabilities = new RobotCapabilities
            {
                VendorId = "sim",
                ChannelId = channelId,
                DisplayName = displayName,
                AxisCount = Axes,
                NominalSampleRateHz = rateHz,
                DefaultPort = deep ? 5021 : 5020, // 가짜 포트 — 시뮬레이터는 실제 접속하지 않는다
                HasJointTorqueSensor = deep,
                HasMotorCurrent = deep,
                HasTemperature = deep,
                IsPassive = true,
            };
        }

        public RobotCapabilities Capabilities { get; }
        public TelemetrySourceState State { get; private set; } = TelemetrySourceState.Disconnected;

        public event EventHandler<RobotTelemetryFrame>? FrameReceived;
        public event EventHandler<TelemetrySourceState>? StateChanged;
        public event EventHandler<string>? Notification;

        public async Task ConnectAsync(RobotEndpoint endpoint, CancellationToken ct = default)
        {
            if (State == TelemetrySourceState.Connected) return;

            // 재연결 시맨틱: 이전 세션 잔재 정리 (계약 규약 — 실제 드라이버와 동일 동작).
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
            _loop = null;

            SetState(TelemetrySourceState.Connecting);
            await Task.Delay(400, ct); // 접속 절차 흉내

            _cts = new CancellationTokenSource();
            _loop = Task.Run(() => GenerateLoopAsync(_cts.Token));
            SetState(TelemetrySourceState.Connected);
            Notification?.Invoke(this, $"가상 컨트롤러 연결(시뮬레이션) — {endpoint.Host} 는 무시됨, 합성 데이터 {Capabilities.NominalSampleRateHz:0}Hz 방출.");
            if (_faultStartSeconds is double fs)
                Notification?.Invoke(this, $"⚠️ 결함 주입 예약: t={fs:0}s 부터 J{FaultAxis + 1} 토크/전류 +{FaultTorqueGain:P0}, 온도 +{FaultTempRiseC}℃ ({FaultRampSeconds:0}s 램프) — CBM 검증용.");
        }

        public async Task DisconnectAsync()
        {
            _cts?.Cancel();
            if (_loop is not null)
            {
                try { await Task.WhenAny(_loop, Task.Delay(500)); } catch { /* 취소 예외 무시 */ }
            }
            _cts?.Dispose();
            _cts = null;
            _loop = null;
            SetState(TelemetrySourceState.Disconnected);
        }

        private async Task GenerateLoopAsync(CancellationToken ct)
        {
            DateTime start = DateTime.UtcNow;
            while (!ct.IsCancellationRequested)
            {
                FrameReceived?.Invoke(this, BuildFrame((DateTime.UtcNow - start).TotalSeconds));
                try { await Task.Delay(_intervalMs, ct); }
                catch (TaskCanceledException) { break; }
            }
        }

        private RobotTelemetryFrame BuildFrame(double t)
        {
            var pos = new float[Axes];
            var vel = new float[Axes];
            var model = new float[Axes];
            var jts = new float[Axes];
            var ext = new float[Axes];
            var cur = new float[Axes];
            var temp = new float[Axes];

            for (int j = 0; j < Axes; j++)
            {
                double w = 2 * Math.PI * 0.1;           // 사이클 10초
                double ph = j * 0.7;
                pos[j] = (float)(HomeDeg[j] + AmplitudeDeg[j] * Math.Sin(w * t + ph));
                vel[j] = (float)(AmplitudeDeg[j] * w * Math.Cos(w * t + ph));

                // 자세 의존 중력 부하 흉내 + 노이즈
                double gravity = GravityScaleNm * Math.Cos(pos[j] * Math.PI / 180.0) * (1.0 - j * 0.12);
                double noise = (_rng.NextDouble() - 0.5) * 0.6;
                model[j] = (float)gravity;
                jts[j] = (float)(gravity + noise);
                ext[j] = (float)(jts[j] - model[j]);
                cur[j] = (float)(Math.Abs(gravity) / TorquePerAmp + 0.4 + Math.Abs(noise) * 0.2);
                temp[j] = (float)(31.0 + j + 1.5 * Math.Sin(t / 45.0));
            }

            // 결함 주입: J3 마찰 증가 흉내 — 실측 토크/전류 상승 + 발열 (모델 토크는 그대로 → 외란도 커짐).
            if (_faultStartSeconds is double faultStart && t >= faultStart)
            {
                double ramp = Math.Min(1.0, (t - faultStart) / FaultRampSeconds);
                jts[FaultAxis] *= (float)(1 + FaultTorqueGain * ramp);
                ext[FaultAxis] = jts[FaultAxis] - model[FaultAxis];
                cur[FaultAxis] *= (float)(1 + FaultTorqueGain * ramp);
                temp[FaultAxis] += (float)(FaultTempRiseC * ramp);
            }

            if (_deep)
            {
                return new RobotTelemetryFrame
                {
                    ReceivedAtUtc = DateTime.UtcNow,
                    ControllerClock = t,
                    VendorId = Capabilities.VendorId,
                    ChannelId = Capabilities.ChannelId,
                    JointPositionDeg = pos,
                    JointVelocityDegS = vel,
                    JointTorqueNm = jts,
                    ModelTorqueNm = model,
                    ExternalTorqueNm = ext,
                    MotorCurrentA = cur,
                    TemperatureC = temp,
                };
            }

            // 범용 채널 모사: 위치만 정규화, 온도·전류는 원시 카운트로(두산 Modbus 규약과 동일 형태).
            var rawTemp = new double[Axes];
            var rawCur = new double[Axes];
            for (int j = 0; j < Axes; j++)
            {
                rawTemp[j] = Math.Round(temp[j]);
                rawCur[j] = Math.Round(cur[j] * 100.0);
            }

            return new RobotTelemetryFrame
            {
                ReceivedAtUtc = DateTime.UtcNow,
                VendorId = Capabilities.VendorId,
                ChannelId = Capabilities.ChannelId,
                JointPositionDeg = pos,
                VendorRaw = new Dictionary<string, double[]>
                {
                    [TelemetrySignals.RawTemperatureKey] = rawTemp,
                    [TelemetrySignals.RawCurrentKey] = rawCur,
                },
            };
        }

        private void SetState(TelemetrySourceState state)
        {
            if (State == state) return;
            State = state;
            StateChanged?.Invoke(this, state);
        }

        public async ValueTask DisposeAsync() => await DisconnectAsync();
    }
}

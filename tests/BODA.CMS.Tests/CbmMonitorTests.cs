using System;
using System.Collections.Generic;
using System.Linq;
using BODA.CMS.Analytics;
using BODA.CMS.Core.Telemetry;
using Xunit;

namespace BODA.CMS.Tests
{
    /// <summary>CBM 엔진 — 기준선 학습·스파이크/드리프트 알림·해제 (P2).</summary>
    public class CbmMonitorTests
    {
        // 테스트용 축소 파라미터: 1초 집계, 3개 학습, 디바운스 2, 해제 2.
        private static readonly CbmOptions Fast = new()
        {
            LearningAggregates = 3,
            SpikeZ = 4,
            SpikeDebounce = 2,
            DriftZ = 3,
            DriftDebounce = 3,
            EwmaAlpha = 0.5,
            ResolveZ = 1.5,
            ResolveDebounce = 2,
            // 이 파일의 기존 시나리오는 σ=0.1 Nm 기준선으로 z를 계산한다 — 신호별 하한(토크 0.5 Nm)은
            // 아래 '정지 상태' 테스트에서 따로 검증하고, 여기서는 비워 z 산식을 그대로 둔다.
            SignalMinStd = new Dictionary<string, double>(),
            // 이 파일의 기존 시나리오는 위치 고정(정지) 프레임으로 z 산식을 검증한다 — 정지 보류는 아래에서 따로.
            HoldWhileStationary = false,
        };

        private static readonly DateTime T0 = new(2026, 7, 7, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>초 단위로 전진하는 토크 프레임(1프레임 = 1집계). 6축 모두 같은 값.</summary>
        private static RobotTelemetryFrame TorqueFrame(int second, double torque) => new()
        {
            ReceivedAtUtc = T0.AddSeconds(second),
            VendorId = "test",
            ChannelId = "ch",
            JointPositionDeg = new float[6],
            JointTorqueNm = Enumerable.Repeat((float)torque, 6).ToArray(),
        };

        private static (CbmMonitor Monitor, List<CbmAlert> Alerts) NewMonitor()
        {
            var monitor = new CbmMonitor(Fast);
            var alerts = new List<CbmAlert>();
            monitor.AlertRaised += alerts.Add;
            return (monitor, alerts);
        }

        /// <summary>기준선 학습용 시퀀스: 10, 10.1, 9.9 (μ=10, σ=0.1) + 다음 버킷 트리거.</summary>
        private static int Learn(CbmMonitor m)
        {
            m.Ingest(TorqueFrame(0, 10.0));
            m.Ingest(TorqueFrame(1, 10.1)); // → 0초 버킷 평가(학습 1)
            m.Ingest(TorqueFrame(2, 9.9));  // → 학습 2
            m.Ingest(TorqueFrame(3, 10.0)); // → 학습 3 (완료)
            return 4; // 다음 프레임 시각
        }

        [Fact]
        public void 러닝스탯은_평균과_표본표준편차를_계산한다()
        {
            var s = new RunningStats();
            foreach (double v in new[] { 10.0, 10.1, 9.9 }) s.Add(v);

            Assert.Equal(10.0, s.Mean, precision: 10);
            Assert.Equal(0.1, s.Std, precision: 10);
        }

        [Fact]
        public void 학습이_끝나면_감시_단계로_전환된다()
        {
            (CbmMonitor m, List<CbmAlert> alerts) = NewMonitor();
            int t = Learn(m);
            m.Ingest(TorqueFrame(t, 10.0)); // 학습 완료 후 첫 정상 평가

            CbmSnapshot snap = m.Snapshot;
            Assert.Equal(CbmPhase.Monitoring, snap.Phase);
            Assert.Equal(100, snap.HealthScore);
            Assert.Empty(alerts); // 학습·정상 구간에서는 무음
        }

        [Fact]
        public void 급변은_디바운스_후_한_번만_Alarm을_낸다()
        {
            (CbmMonitor m, List<CbmAlert> alerts) = NewMonitor();
            int t = Learn(m);

            // z = (20-10)/0.1 = 100 ≥ SpikeZ. 디바운스 2회 충족 시점에 1회 발화.
            m.Ingest(TorqueFrame(t++, 20.0));
            m.Ingest(TorqueFrame(t++, 20.0));
            m.Ingest(TorqueFrame(t++, 20.0)); // 버킷 마감 트리거

            CbmAlert[] spikes = alerts.Where(a => a.Kind == "급변").ToArray();
            Assert.Equal(6, spikes.Length); // 6축 동일 신호 → 축마다 1건, 중복 발화 없음
            Assert.All(spikes, a => Assert.Equal(CbmSeverity.Alarm, a.Severity));
            Assert.All(spikes, a => Assert.Equal("토크Nm", a.Signal));

            Assert.True(m.Snapshot.HealthScore <= 5); // z가 크므로 건강도 바닥
            Assert.Equal(6, m.Snapshot.ActiveAlertCount);
        }

        [Fact]
        public void 정상_복귀하면_해제_통지가_나온다()
        {
            (CbmMonitor m, List<CbmAlert> alerts) = NewMonitor();
            int t = Learn(m);

            // 알람 유발
            m.Ingest(TorqueFrame(t++, 20.0));
            m.Ingest(TorqueFrame(t++, 20.0));
            m.Ingest(TorqueFrame(t++, 20.0));
            alerts.Clear();

            // 정상 복귀 (EWMA가 내려올 시간 포함 넉넉히)
            for (int i = 0; i < 10; i++) m.Ingest(TorqueFrame(t++, 10.0));

            Assert.Contains(alerts, a => a.Kind == "복귀" && a.Severity == CbmSeverity.Info);
            Assert.Equal(0, m.Snapshot.ActiveAlertCount);
        }

        [Fact]
        public void 완만한_드리프트는_Warning으로_잡는다()
        {
            var options = Fast with { SpikeZ = 1000 }; // 스파이크 경로 차단 — 드리프트만 검증
            var m = new CbmMonitor(options);
            var alerts = new List<CbmAlert>();
            m.AlertRaised += alerts.Add;

            int t = Learn(m);
            // EWMA(α=0.5)가 10.6으로 수렴 → driftZ = 0.6/0.1 = 6 ≥ 3, 디바운스 3회.
            for (int i = 0; i < 8; i++) m.Ingest(TorqueFrame(t++, 10.6));

            CbmAlert[] drifts = alerts.Where(a => a.Kind == "드리프트").ToArray();
            Assert.NotEmpty(drifts);
            Assert.All(drifts, a => Assert.Equal(CbmSeverity.Warning, a.Severity));
        }

        [Fact]
        public void 위치와_속도는_감시하지_않는다()
        {
            (CbmMonitor m, _) = NewMonitor();
            var frame = new RobotTelemetryFrame
            {
                ReceivedAtUtc = T0,
                VendorId = "test",
                ChannelId = "ch",
                JointPositionDeg = new float[] { 1, 2, 3, 4, 5, 6 },
                JointVelocityDegS = new float[6],
            };
            m.Ingest(frame);
            m.Ingest(new RobotTelemetryFrame
            {
                ReceivedAtUtc = T0.AddSeconds(1),
                VendorId = "test",
                ChannelId = "ch",
                JointPositionDeg = new float[6],
            });

            CbmSnapshot snap = m.Snapshot;
            Assert.Equal(0, snap.MonitoredCount);
            Assert.Equal(CbmPhase.Monitoring, snap.Phase); // 감시할 신호가 없으면 "감시 신호 없음"으로 정착
            Assert.Equal("감시 신호 없음", snap.WorstDescription);
        }

        /// <summary>초 단위로 전진하는 온도 프레임. 6축 모두 같은 값.</summary>
        private static RobotTelemetryFrame TempFrame(int second, double tempC) => new()
        {
            ReceivedAtUtc = T0.AddSeconds(second),
            VendorId = "test",
            ChannelId = "ch",
            JointPositionDeg = new float[6],
            TemperatureC = Enumerable.Repeat((float)tempC, 6).ToArray(),
        };

        /// <summary>온도 기준선 학습(30℃ 부근) + 다음 프레임 시각 반환.</summary>
        private static int LearnTemp(CbmMonitor m)
        {
            for (int i = 0; i <= 3; i++) m.Ingest(TempFrame(i, 30.0));
            return 4;
        }

        [Fact]
        public void 온도_웜업은_건강도에_영향이_없다()
        {
            // 실기 증상 재현: 콜드 스타트(30℃) 기준선 학습 후 수 시간 가동으로 55℃까지 상승.
            // 기준선 z 방식이면 σ 하한(0.3℃) 때문에 z≈83 → 건강도 0. 절대 임계 방식은 100 유지.
            (CbmMonitor m, List<CbmAlert> alerts) = NewMonitor();
            int t = LearnTemp(m);
            foreach (double temp in new[] { 40.0, 50.0, 55.0, 59.0 }) m.Ingest(TempFrame(t++, temp));

            Assert.Equal(100, m.Snapshot.HealthScore);
            Assert.Empty(alerts);
        }

        [Fact]
        public void 온도는_경고임계부터_선형으로_감점된다()
        {
            (CbmMonitor m, _) = NewMonitor();
            int t = LearnTemp(m);
            // 67.5℃ = 경고(60)~알람(75)의 중간 → 의사 z = 3 → 건강도 100 - 25×(3-1) = 50.
            m.Ingest(TempFrame(t++, 67.5));
            m.Ingest(TempFrame(t++, 67.5)); // 버킷 마감 트리거

            Assert.Equal(50, m.Snapshot.HealthScore);
        }

        [Fact]
        public void 온도_순간_블립은_디바운스로_무시된다()
        {
            (CbmMonitor m, List<CbmAlert> alerts) = NewMonitor();
            int t = LearnTemp(m);
            m.Ingest(TempFrame(t++, 76.0)); // 1버킷만 알람 임계 초과(블립)
            for (int i = 0; i < 4; i++) m.Ingest(TempFrame(t++, 45.0));

            Assert.Empty(alerts);
            Assert.Equal(100, m.Snapshot.HealthScore); // 복구 후 만점
        }

        [Fact]
        public void 온도_알람임계_지속시_과열_Alarm_후_복귀된다()
        {
            (CbmMonitor m, List<CbmAlert> alerts) = NewMonitor();
            int t = LearnTemp(m);

            // 80℃ 지속 — 디바운스(2) 충족 시 "과열" Alarm.
            for (int i = 0; i < 3; i++) m.Ingest(TempFrame(t++, 80.0));
            CbmAlert[] overheats = alerts.Where(a => a.Kind == "과열").ToArray();
            Assert.Equal(6, overheats.Length); // 축마다 1건, 중복 없음
            Assert.All(overheats, a => Assert.Equal(CbmSeverity.Alarm, a.Severity));
            Assert.Equal(0, m.Snapshot.HealthScore); // 알람 임계 초과 = 0점

            // 경고 임계 아래로 복귀 — 해제 통지.
            alerts.Clear();
            for (int i = 0; i < 4; i++) m.Ingest(TempFrame(t++, 45.0));
            Assert.Contains(alerts, a => a.Kind == "복귀" && a.Severity == CbmSeverity.Info);
            Assert.Equal(0, m.Snapshot.ActiveAlertCount);
        }

        [Fact]
        public void VendorRaw_신호도_감시_대상이다()
        {
            (CbmMonitor m, _) = NewMonitor();
            var frame = new RobotTelemetryFrame
            {
                ReceivedAtUtc = T0,
                VendorId = "doosan",
                ChannelId = "modbus",
                JointPositionDeg = new float[6],
                VendorRaw = new Dictionary<string, double[]> { ["cur_raw"] = new double[6] },
            };
            m.Ingest(frame);
            m.Ingest(TorqueFrame(1, 10)); // 버킷 마감

            Assert.True(m.Snapshot.MonitoredCount >= 6); // cur_raw 6축이 상태로 등록됨
        }

        // ── 정지 상태 오탐 회귀 (2026-12 현장: 로봇 정지 10분 후 이상탐지) ──────────────

        /// <summary>엔진 기본값 그대로(신호별 하한·제외 신호 포함) + 학습만 3집계로 단축.</summary>
        private static (CbmMonitor Monitor, List<CbmAlert> Alerts) NewDefaultMonitor()
        {
            var monitor = new CbmMonitor(CbmOptions.Default with { LearningAggregates = 3 });
            var alerts = new List<CbmAlert>();
            monitor.AlertRaised += alerts.Add;
            return (monitor, alerts);
        }

        /// <summary>동작 중 위치 — 매초 1°씩 이동(창 간 평균 이동 ≥ 임계).</summary>
        private static float[] Moving(int second) => Enumerable.Repeat((float)second, 6).ToArray();

        private static RobotTelemetryFrame CurrentFrame(int second, double amps, bool moving = true) => new()
        {
            ReceivedAtUtc = T0.AddSeconds(second),
            VendorId = "test",
            ChannelId = "ch",
            JointPositionDeg = moving ? Moving(second) : new float[6],
            MotorCurrentA = Enumerable.Repeat((float)amps, 6).ToArray(),
        };

        private static RobotTelemetryFrame ModbusFrame(int second, double tempRaw, double curRaw) => new()
        {
            ReceivedAtUtc = T0.AddSeconds(second),
            VendorId = "doosan",
            ChannelId = "modbus",
            JointPositionDeg = Moving(second),
            VendorRaw = new Dictionary<string, double[]>
            {
                [TelemetrySignals.RawTemperatureKey] = Enumerable.Repeat(tempRaw, 6).ToArray(),
                [TelemetrySignals.RawCurrentKey] = Enumerable.Repeat(curRaw, 6).ToArray(),
            },
        };

        [Fact]
        public void 평평한_기준선의_전류는_미세한_느린_변화로_알림을_내지_않는다()
        {
            (CbmMonitor m, List<CbmAlert> alerts) = NewDefaultMonitor();
            int t = 0;
            // 유지전류 0 근처에서 완전히 평평한 기준선(유지 토크 없는 축) → 학습 σ = 0 (예전 실효 σ 0.001 A).
            for (; t < 4; t++) m.Ingest(CurrentFrame(t, 0.0));

            // 10분 동안 0.2 A까지 서서히 변한다 (발열·마찰 변화 수준). 예전 하한이면 z≈200.
            for (int i = 0; i < 600; i++, t++) m.Ingest(CurrentFrame(t, 0.2 * i / 600.0));

            Assert.Empty(alerts);
            Assert.All(m.DetailSnapshot, d => Assert.True(Math.Abs(d.Z) < 2.5, $"z={d.Z}"));
        }

        [Fact]
        public void 신호별_하한이_있어도_실제_전류_급변은_잡는다()
        {
            (CbmMonitor m, List<CbmAlert> alerts) = NewDefaultMonitor();
            int t = 0;
            for (; t < 4; t++) m.Ingest(CurrentFrame(t, 0.0));
            for (int i = 0; i < 5; i++, t++) m.Ingest(CurrentFrame(t, 0.8)); // 0.8 A 계단 → z=8

            Assert.Contains(alerts, a => a.Kind == "급변" && a.Signal == TelemetrySignals.CurrentLabel);
        }

        [Fact]
        public void 원시_온도는_CBM_감시에서_제외되고_원시_전류는_계속_감시한다()
        {
            (CbmMonitor m, List<CbmAlert> alerts) = NewDefaultMonitor();
            int t = 0;
            for (; t < 4; t++) m.Ingest(ModbusFrame(t, 31, 2739));

            // 정지 웜업: 원시 온도 31 → 36 (예전엔 1카운트 = z≈3.2, 5카운트 = z≈16 으로 알람).
            for (int i = 0; i < 120; i++, t++) m.Ingest(ModbusFrame(t, 31 + i / 20, 2739));

            Assert.Empty(alerts);
            Assert.DoesNotContain(m.DetailSnapshot, d => d.Signal == TelemetrySignals.RawTemperatureKey);
            Assert.Contains(m.DetailSnapshot, d => d.Signal == TelemetrySignals.RawCurrentKey);
        }

        [Fact]
        public void 실효_시그마는_신호별_하한_절대_하한_상대_하한_중_가장_큰_값이다()
        {
            CbmOptions o = CbmOptions.Default;
            Assert.Equal(0.1, o.EffectiveStd(TelemetrySignals.CurrentLabel, 0, 0), precision: 10);      // 신호별
            Assert.Equal(0.3, o.EffectiveStd(TelemetrySignals.CurrentLabel, 0, 30), precision: 10);     // 상대 1%
            Assert.Equal(0.5, o.EffectiveStd(TelemetrySignals.CurrentLabel, 0.5, 0), precision: 10);    // 학습 σ
            Assert.Equal(1e-3, o.EffectiveStd("미정의신호", 0, 0), precision: 10);                       // 절대
            Assert.Equal(1.0, o.EffectiveStd(TelemetrySignals.ExternalTorqueLabel, 0, 0), precision: 10);
            Assert.Equal(30, o.EffectiveStd(TelemetrySignals.RawCurrentKey, 0, 20, signalScale: 3000), precision: 10); // 축 규모 1%
        }

        [Fact]
        public void 평균이_0_근처인_축은_같은_신호의_다른_축_크기를_하한_기준으로_쓴다()
        {
            (CbmMonitor m, List<CbmAlert> alerts) = NewDefaultMonitor();
            // J1~J6 원시 전류: J1·J6 은 유지 전류가 거의 없고(20·10카운트), J3 은 6900카운트 — 스케일 미확정 원시값.
            double[] hold = { 20, 2739, 6900, 1626, 1796, 10 };
            RobotTelemetryFrame Frame(int s, double j1Offset) => new()
            {
                ReceivedAtUtc = T0.AddSeconds(s),
                VendorId = "doosan",
                ChannelId = "modbus",
                JointPositionDeg = Moving(s),
                VendorRaw = new Dictionary<string, double[]>
                {
                    [TelemetrySignals.RawCurrentKey] = hold.Select((h, j) => j == 0 ? h + j1Offset : h).ToArray(),
                },
            };

            int t = 0;
            for (; t < 4; t++) m.Ingest(Frame(t, 0));
            // J1 +40카운트 (J3 크기의 0.6%) — 예전 하한(1카운트·μ의 1%=0.2)이면 z=40, 지금은 하한 69 → z≈0.6.
            for (int i = 0; i < 30; i++, t++) m.Ingest(Frame(t, 40));
            Assert.Empty(alerts);

            // J1 +400카운트 — 다른 축 크기 대비로도 뚜렷한 변화는 알람.
            for (int i = 0; i < 5; i++, t++) m.Ingest(Frame(t, 400));
            Assert.Contains(alerts, a => a.Kind == "급변" && a.AxisIndex == 0);
        }

        // ── 정지/동작 구분 (2026-12: 정지 중 학습한 기준선 · 서보오프 유지전류 변화) ─────────────

        [Fact]
        public void 정지_구간은_기준선_학습에_쓰지_않고_판정도_보류한다()
        {
            (CbmMonitor m, List<CbmAlert> alerts) = NewDefaultMonitor();
            int t = 0;

            // 시작부터 20초 정지(서보오프 — 유지전류 0): 학습이 진행되지 않는다.
            for (; t < 20; t++) m.Ingest(CurrentFrame(t, 0.0, moving: false));
            Assert.True(m.Snapshot.Stationary);
            Assert.Equal(CbmPhase.Learning, m.Snapshot.Phase);
            Assert.All(m.DetailSnapshot, d => Assert.False(d.Learned));

            // 가동(유지전류 3 A): 동작 창으로만 기준선을 잡는다 — 예전엔 정지 0 A 로 잡혀 z 수천이 났다.
            for (int i = 0; i < 6; i++, t++) m.Ingest(CurrentFrame(t, 3.0));
            Assert.False(m.Snapshot.Stationary);
            Assert.Equal(CbmPhase.Monitoring, m.Snapshot.Phase);
            Assert.Empty(alerts);

            // 다시 정지·서보오프 60초 (3 A → 0 A): 판정 보류 — 알림 없음.
            for (int i = 0; i < 60; i++, t++) m.Ingest(CurrentFrame(t, 0.0, moving: false));
            Assert.True(m.Snapshot.Stationary);
            Assert.Empty(alerts);

            // 재가동: 정상 3 A 는 무음, 실제 급변(4.5 A)은 잡는다.
            for (int i = 0; i < 10; i++, t++) m.Ingest(CurrentFrame(t, 3.0));
            Assert.Empty(alerts);
            for (int i = 0; i < 5; i++, t++) m.Ingest(CurrentFrame(t, 4.5));
            Assert.Contains(alerts, a => a.Kind == "급변" && a.Signal == TelemetrySignals.CurrentLabel);
        }

        [Fact]
        public void 정지_중에도_온도는_판정한다()
        {
            (CbmMonitor m, List<CbmAlert> alerts) = NewDefaultMonitor();
            RobotTelemetryFrame F(int s, double temp, bool moving) => new()
            {
                ReceivedAtUtc = T0.AddSeconds(s),
                VendorId = "test",
                ChannelId = "ch",
                JointPositionDeg = moving ? Moving(s) : new float[6],
                MotorCurrentA = Enumerable.Repeat(3f, 6).ToArray(),
                TemperatureC = Enumerable.Repeat((float)temp, 6).ToArray(),
            };
            int t = 0;
            for (; t < 6; t++) m.Ingest(F(t, 30, moving: true));
            for (int i = 0; i < 6; i++, t++) m.Ingest(F(t, 80, moving: false)); // 정지 중 과열

            Assert.True(m.Snapshot.Stationary);
            Assert.Contains(alerts, a => a.Kind == "과열");
            Assert.DoesNotContain(alerts, a => a.Signal == TelemetrySignals.CurrentLabel);
        }

        [Fact]
        public void 정지_보류를_끄면_예전처럼_정지_중에도_판정한다()
        {
            var m = new CbmMonitor(CbmOptions.Default with { LearningAggregates = 3, HoldWhileStationary = false });
            var alerts = new List<CbmAlert>();
            m.AlertRaised += alerts.Add;
            int t = 0;
            for (; t < 4; t++) m.Ingest(CurrentFrame(t, 3.0, moving: false));
            for (int i = 0; i < 5; i++, t++) m.Ingest(CurrentFrame(t, 0.0, moving: false));

            Assert.True(m.Snapshot.Stationary);           // 정지로 인식은 하지만
            Assert.Contains(alerts, a => a.Kind == "급변"); // 보류하지 않고 예전처럼 판정
        }

        [Fact]
        public void 동작은_창_안_위치_범위나_창_간_평균_이동이_임계_이상일_때다()
        {
            (CbmMonitor m, _) = NewDefaultMonitor();
            int bucket = 0;
            // 10Hz 프레임 10개 = 1초 창 1개. 창 마감은 다음 창 첫 프레임에서 일어난다.
            void Window(Func<int, float> posAt)
            {
                for (int k = 0; k < 10; k++)
                    m.Ingest(new RobotTelemetryFrame
                    {
                        ReceivedAtUtc = T0.AddSeconds(bucket).AddMilliseconds(k * 100),
                        VendorId = "test",
                        ChannelId = "ch",
                        JointPositionDeg = new[] { posAt(k), 0, 0, 0, 0, 0 },
                        MotorCurrentA = new float[6],
                    });
                bucket++;
            }

            Window(_ => 0f);              // 창0: 고정
            Window(_ => 0.1f);            // 창1: 0.1° 깜빡임(Modbus 1카운트) → 창0 마감: 정지
            Assert.True(m.Snapshot.Stationary);
            Window(k => k * 0.05f);       // 창2: 0→0.45° 램프 → 창1 마감: 평균 이동 0.1 < 0.2 → 정지
            Assert.True(m.Snapshot.Stationary);
            Window(_ => 5f);              // 창3 → 창2 마감: 창 안 범위 0.45 ≥ 0.2 → 동작
            Assert.False(m.Snapshot.Stationary);
            Window(_ => 5f);              // 창4 → 창3 마감: 평균 0.225 → 5 이동 → 동작
            Assert.False(m.Snapshot.Stationary);
            Window(_ => 5f);              // 창5 → 창4 마감: 고정 → 정지
            Assert.True(m.Snapshot.Stationary);
        }
    }
}

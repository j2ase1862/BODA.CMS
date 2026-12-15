using BODA.CMS.Core.Telemetry;

namespace BODA.CMS.Analytics
{
    /// <summary>CBM 판정 파라미터. 기본값은 10~100Hz 스트림·1초 집계 기준의 보수적 설정.</summary>
    public sealed record CbmOptions
    {
        public static CbmOptions Default { get; } = new();

        /// <summary>집계 창(초) — 프레임을 이 단위 평균으로 눌러서 판정(고주파 노이즈 억제).</summary>
        public int AggregationSeconds { get; init; } = 1;

        /// <summary>신호·축별 기준선 학습에 쓰는 집계 수 (기본 60 = 약 1분). 학습 중에는 알림 없음.</summary>
        public int LearningAggregates { get; init; } = 60;

        /// <summary>급변(스파이크) 판정 z-임계. |z| ≥ 이 값이 연속 <see cref="SpikeDebounce"/>회면 Alarm.</summary>
        public double SpikeZ { get; init; } = 4.0;
        public int SpikeDebounce { get; init; } = 3;

        /// <summary>드리프트(추세) 판정 — EWMA(지수평활)의 z가 연속 <see cref="DriftDebounce"/>회 초과하면 Warning.</summary>
        public double DriftZ { get; init; } = 3.0;
        public int DriftDebounce { get; init; } = 10;
        public double EwmaAlpha { get; init; } = 0.1;

        /// <summary>해제: 활성 알림 상태에서 |z|가 이 값 밑으로 연속 <see cref="ResolveDebounce"/>회면 복귀 통지.</summary>
        public double ResolveZ { get; init; } = 1.5;
        public int ResolveDebounce { get; init; } = 5;

        /// <summary>기준선 σ 하한 — 거의 상수인 신호가 미세 잡음에 과민 알람하는 것을 막는다.
        /// 실효 σ = max(σ, 신호별 하한(<see cref="SignalMinStd"/>, 없으면 AbsoluteMinStd),
        ///              RelativeMinStd × |μ|, AxisScaleRelativeMinStd × 같은 신호 축들의 최대 |μ|).</summary>
        public double AbsoluteMinStd { get; init; } = 1e-3;
        public double RelativeMinStd { get; init; } = 0.01;

        /// <summary>
        /// 신호 규모 기준 하한 — 같은 채널·같은 신호의 축들 중 가장 큰 |기준선 평균|의 이 비율.
        /// 유지 토크가 없는 축(J1·J6 등)은 평균이 0 근처라 상대 하한이 무력하고, 원시 신호(cur_raw 등)는
        /// 스케일을 몰라 단위 하한도 정할 수 없다. 그 로봇·그 신호의 실제 크기를 기준으로 삼으면 단위 없이도
        /// "다른 축 크기의 1% 미만 변화"로는 z가 커지지 않는다 (2026-12 정지 오탐 재현에서 cur_raw 잔여 오탐 해소).
        /// </summary>
        public double AxisScaleRelativeMinStd { get; init; } = 0.01;

        /// <summary>
        /// 신호별 σ 절대 하한(신호 단위) — 측정 분해능·잡음보다 작은 변화로는 z가 커지지 않게 한다.
        ///
        /// 배경(현장 2026-12): 로봇이 정지한 채 기준선을 학습하면 신호가 거의 평평해 σ가 0.001까지
        /// 떨어지고, 10분 남짓의 미세한 발열·유지전류 변화만으로 z가 수십~수천이 돼 오탐이 났다.
        /// 평균이 0 근처인 축(유지 토크가 없는 축)은 상대 하한(1%·|μ|)도 효과가 없어 단위 기반 하한이 필요하다.
        /// 값은 보수적 초기값 — 현장 데이터로 조정하고, Collector는 "Collector:Cbm:SignalMinStd"로 재정의한다.
        /// ⚠ 바꾸면 tools/ml/retrain_anomaly.py 의 SIGNAL_MIN_STD 도 같이 바꿔야 ML z-공간이 정합된다.
        /// </summary>
        public IReadOnlyDictionary<string, double> SignalMinStd { get; init; } = DefaultSignalMinStd;

        /// <remarks>중첩 홀더로 둔다 — 정적 초기화는 선언 순서대로라, 위의 <see cref="Default"/>가
        /// 이 사전보다 먼저 만들어지면 SignalMinStd 가 null 이 된다(실제로 겪은 회귀).</remarks>
        public static IReadOnlyDictionary<string, double> DefaultSignalMinStd => SignalFloors.Default;

        private static class SignalFloors
        {
            public static readonly IReadOnlyDictionary<string, double> Default = new Dictionary<string, double>
            {
                [TelemetrySignals.CurrentLabel] = 0.1,          // A
                [TelemetrySignals.JointTorqueLabel] = 0.5,      // Nm (토크센서 실측)
                [TelemetrySignals.ModelTorqueLabel] = 0.5,      // Nm (동역학 추정)
                [TelemetrySignals.ExternalTorqueLabel] = 1.0,   // Nm (실측 − 모델 → 두 오차가 겹친다)
                [TelemetrySignals.RawCurrentKey] = 1.0,         // 카운트 — 스케일 미확정이라 양자화 1단위만 보장
                [TelemetrySignals.RawTorqueKey] = 1.0,          // 카운트
            };
        }

        /// <summary>실효 σ — 런타임 판정과 학습 스크립트(effective_std)가 같은 규칙을 써야 한다.</summary>
        /// <param name="signalScale">같은 채널·같은 신호의 학습 완료 축들 중 최대 |기준선 평균| (모르면 0).</param>
        public double EffectiveStd(string signal, double std, double mean, double signalScale = 0)
        {
            double floor = SignalMinStd.TryGetValue(signal, out double f) ? Math.Max(f, AbsoluteMinStd) : AbsoluteMinStd;
            return Math.Max(Math.Max(std, floor),
                Math.Max(RelativeMinStd * Math.Abs(mean), AxisScaleRelativeMinStd * Math.Abs(signalScale)));
        }

        /// <summary>
        /// 감시 제외 신호.
        /// - 위치/속도(정규화·원시): 동작 의존이라 건강 지표가 아니다.
        /// - 원시 온도(temp_raw): 웜업·냉각 드리프트가 정상인데 정수 카운트라 1카운트 변화가 곧 z≈3이 된다.
        ///   스케일이 미확정이라 ℃ 절대 임계도 걸 수 없어 제외한다 — 드라이버가 스케일을 확정해
        ///   TemperatureC 로 올리면 아래 절대 임계 판정이 자동으로 적용된다.
        /// </summary>
        public IReadOnlySet<string> ExcludedSignals { get; init; } = new HashSet<string>
        {
            TelemetrySignals.PositionLabel, TelemetrySignals.VelocityLabel,
            TelemetrySignals.RawVelocityKey, TelemetrySignals.RawTemperatureKey,
        };

        /// <summary>
        /// 동작 판정 임계(°) — 집계 창 안의 위치 범위(max−min) 또는 직전 창 대비 평균 위치 변화가
        /// 어느 한 축이라도 이 값 이상이면 그 창은 "동작", 아니면 "정지".
        /// 위치는 모든 벤더 프레임의 필수 신호이고 DB(position_deg)에도 남아 재학습 스크립트가 같은 판정을 재현한다.
        /// 0.2°: 두산 Modbus 위치 분해능(0.1°/count) 한 카운트 깜빡임은 정지로 남고, 1°/s 이상 움직이면 동작.
        /// </summary>
        public double MotionThresholdDeg { get; init; } = 0.2;

        /// <summary>
        /// 정지 중에는 부하 신호(전류·토크·외란·원시 전류 등)의 기준선 학습과 z 판정을 보류한다. 온도는 계속 판정.
        ///
        /// 배경(2026-12 현장): 정지 중에는 서보 오프·브레이크 체결로 유지전류가 0 ↔ 수 A 로 바뀌는데,
        /// 이를 벤더 중립적으로 구분할 신호가 없다. 정지 1분으로 학습한 기준선이 가동 후 z 수천(J3 전류 z=4568)을
        /// 내던 것도 같은 원인 — 기준선을 동작 구간에서만 잡으면 이 경로가 원천 차단된다.
        /// 정지 중 건강도·알림은 마지막 동작 구간 기준으로 유지되고, 화면에 "정지 · 판정 보류"로 표시된다.
        /// false 면 예전처럼 동작/정지 구분 없이 판정한다.
        /// </summary>
        public bool HoldWhileStationary { get; init; } = true;

        /// <summary>온도 경고 임계(℃) — 이 아래에서는 온도가 건강도·알림에 전혀 영향을 주지 않는다.
        /// 온도는 웜업(기동 후 수십 분 상승)이 정상 거동이라 기준선 z 판정이 부적합해,
        /// 온도 신호만 절대 임계로 판정한다: 경고 아래 100점 ↔ 알람에서 0점 선형.</summary>
        public double TemperatureWarnC { get; init; } = 60;

        /// <summary>온도 알람 임계(℃) — 이 이상이 디바운스 지속되면 "과열" Alarm.</summary>
        public double TemperatureAlarmC { get; init; } = 75;
    }
}

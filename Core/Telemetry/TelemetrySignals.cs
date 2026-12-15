using System;
using System.Collections.Generic;

namespace BODA.CMS.Core.Telemetry
{
    /// <summary>
    /// 프레임에 존재하는 신호(라벨 + 축별 값 + 표시 형식)의 단일 열거 원천 —
    /// 판독 표·차트·CBM이 같은 라벨 체계를 공유한다(벤더 무관).
    /// </summary>
    public static class TelemetrySignals
    {
        public const string PositionLabel = "위치°";
        public const string VelocityLabel = "속도°/s";
        public const string TemperatureLabel = "온도℃";
        public const string JointTorqueLabel = "토크Nm";
        public const string ModelTorqueLabel = "모델Nm";
        public const string ExternalTorqueLabel = "외란Nm";
        public const string CurrentLabel = "전류A";

        // ── VendorRaw 공용 키 규약 (스케일 미확정 원시 신호) ─────────────────────
        // 드라이버마다 원본 필드명은 달라도 같은 물리량이면 같은 키를 쓴다 — 분석 계층이
        // 벤더 분기 없이 "이 원시 신호가 무엇인지" 알 수 있게 하는 유일한 근거.

        /// <summary>원시 온도(카운트). 웜업·냉각 드리프트가 정상 거동이고 스케일이 미확정이라 CBM z 판정에서 제외한다.</summary>
        public const string RawTemperatureKey = "temp_raw";
        /// <summary>원시 전류(또는 전류/토크 혼합) 카운트.</summary>
        public const string RawCurrentKey = "cur_raw";
        /// <summary>원시 토크 카운트.</summary>
        public const string RawTorqueKey = "tor_raw";
        /// <summary>원시 관절 속도. 위치·속도와 같이 동작 의존이라 CBM 감시에서 제외한다.</summary>
        public const string RawVelocityKey = "vel_raw";

        public static IEnumerable<(string Label, double[] Values, string Format)> Enumerate(RobotTelemetryFrame f)
        {
            static double[] D(float[] v) => Array.ConvertAll(v, x => (double)x);

            yield return (PositionLabel, D(f.JointPositionDeg), "0.00");

            if (f.JointVelocityDegS is { } vel) yield return (VelocityLabel, D(vel), "0.0");
            if (f.JointTorqueNm is { } jts) yield return (JointTorqueLabel, D(jts), "0.00");
            if (f.ModelTorqueNm is { } mdl) yield return (ModelTorqueLabel, D(mdl), "0.00");
            if (f.ExternalTorqueNm is { } ext) yield return (ExternalTorqueLabel, D(ext), "0.00");
            if (f.MotorCurrentA is { } cur) yield return (CurrentLabel, D(cur), "0.00");
            if (f.TemperatureC is { } tmp) yield return (TemperatureLabel, D(tmp), "0.0");

            if (f.VendorRaw is not null)
                foreach ((string key, double[] raw) in f.VendorRaw)
                    yield return (key, raw, "0");
        }

        /// <summary>프레임에서 라벨에 해당하는 축별 값 추출. 없으면 null.</summary>
        public static double[]? Extract(RobotTelemetryFrame f, string label)
        {
            foreach ((string l, double[] values, _) in Enumerate(f))
                if (l == label) return values;
            return null;
        }
    }
}

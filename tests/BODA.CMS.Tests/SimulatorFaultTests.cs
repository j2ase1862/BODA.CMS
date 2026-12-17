using System.Reflection;
using BODA.CMS.Analytics;
using BODA.CMS.Core.Telemetry;
using BODA.CMS.Drivers.Simulated;
using Xunit;
using Xunit.Abstractions;

namespace BODA.CMS.Tests
{
    /// <summary>시뮬레이터 결함 주입(가상 Pro, t=100s J3 +35%)이 기본 CBM 설정으로 잡히는지 — 앱 체험·데모 회귀 검사.</summary>
    public class SimulatorFaultTests
    {
        private readonly ITestOutputHelper _out;
        public SimulatorFaultTests(ITestOutputHelper output) => _out = output;

        private static readonly DateTime T0 = new(2026, 12, 16, 0, 0, 0, DateTimeKind.Utc);

        [Fact]
        public void ProSimulatorFault_IsDetectedOnJ3()
        {
            var sim = new SimulatedRobotSource("pro", "가상 Pro", rateHz: 100, deep: true, faultStartSeconds: 100);
            MethodInfo build = typeof(SimulatedRobotSource).GetMethod("BuildFrame", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var cbm = new CbmMonitor(CbmOptions.Default);
            // 프레임은 init 전용 클래스 — 수신 시각만 시뮬레이션 시각으로 바꿔 넣는다(실시간 대기 없이 250초 재생)
            PropertyInfo received = typeof(RobotTelemetryFrame).GetProperty(nameof(RobotTelemetryFrame.ReceivedAtUtc))!;
            var alerts = new List<(double T, CbmAlert A)>();
            double now = 0;
            cbm.AlertRaised += a => alerts.Add((now, a));

            for (int i = 0; i <= 250 * 100; i++)
            {
                now = i / 100.0;
                var f = (RobotTelemetryFrame)build.Invoke(sim, new object[] { now })!;
                received.SetValue(f, T0.AddSeconds(now));
                cbm.Ingest(f);
            }

            foreach (var d in cbm.DetailSnapshot.Where(d => d.Axis == 2))
                _out.WriteLine($"J3 {d.Signal}: z={d.Z:0.00} drift={d.DriftZ:0.00} learned={d.Learned}");
            foreach (var (t, a) in alerts.Take(20))
                _out.WriteLine($"{t,6:0.0}s {a}");

            Assert.Contains(alerts, x => x.T >= 100 && x.A.AxisIndex == 2);
            Assert.DoesNotContain(alerts, x => x.T < 100);
        }
    }
}

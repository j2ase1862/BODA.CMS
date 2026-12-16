using BODA.CMS.Services;
using BODA.CMS.Views;
using Xunit;

namespace BODA.CMS.Tests
{
    /// <summary>감시 서버 함께 업데이트 판단(LocalCollector) · 버전 불일치 경고(CollectorVersionProbe) · 업데이트 창 안내 문구.</summary>
    public class CollectorUpdateTests
    {
        private static readonly Version Latest = new(0, 7, 11);

        [Theory]
        [InlineData(true, "0.7.10", true)]   // MSI 설치·구버전 → 함께 업데이트
        [InlineData(true, null, true)]       // MSI 설치·버전 읽기 실패 → 올린다(MajorUpgrade 가 판단)
        [InlineData(true, "0.7.11", false)]  // 같은 버전 → 재설치 안 함
        [InlineData(true, "0.7.11.0", false)] // 4자리 표기도 같은 버전
        [InlineData(true, "0.8.0", false)]   // 더 새 버전
        [InlineData(false, null, false)]     // MSI 아님(압축본·미설치) → 건드리지 않음
        public void LocalCollector_NeedsUpdate(bool msi, string? version, bool expected)
        {
            var local = new LocalCollector(ServiceInstalled: true, MsiInstalled: msi, version is null ? null : new Version(version));
            Assert.Equal(expected, local.NeedsUpdate(Latest));
        }

        [Fact]
        public void LocalCollector_Detect_DoesNotThrow()
        {
            LocalCollector local = LocalCollector.Detect(); // 개발 PC 상태와 무관하게 예외 없이 끝나야 한다
            Assert.True(!local.MsiInstalled || local.MsiVersion is null || local.MsiVersion.Major >= 0);
        }

        [Fact]
        public void VersionProbe_Unreachable_NoWarning()
        {
            Assert.Equal(string.Empty, CollectorVersionProbe.Unreachable.DescribeGap(Latest, "hint"));
            Assert.Equal(string.Empty, CollectorVersionProbe.Unreachable.ShortGap(Latest));
        }

        [Fact]
        public void VersionProbe_Legacy_WarnsWithHint()
        {
            var probe = new CollectorVersionProbe(true, null);
            Assert.True(probe.IsLegacy);
            string w = probe.DescribeGap(Latest, "업데이트 버튼으로 올리세요.");
            Assert.Contains("v0.7.10 이하", w);
            Assert.EndsWith("업데이트 버튼으로 올리세요.", w);
            Assert.Equal("⚠ 감시 서버 구버전 — 업데이트 필요", probe.ShortGap(Latest));
        }

        [Fact]
        public void VersionProbe_Older_WarnsWithHint()
        {
            var probe = new CollectorVersionProbe(true, new Version(0, 7, 10));
            string w = probe.DescribeGap(Latest, "HINT");
            Assert.Contains("감시 서버 v0.7.10", w);
            Assert.Contains("모니터 앱 v0.7.11", w);
            Assert.EndsWith("HINT", w);
            Assert.Equal("⚠ 감시 서버 v0.7.10 — 업데이트 필요", probe.ShortGap(Latest));
        }

        [Fact]
        public void VersionProbe_Newer_AsksAppUpdate_WithoutCollectorHint()
        {
            var probe = new CollectorVersionProbe(true, new Version(0, 7, 12));
            string w = probe.DescribeGap(Latest, "HINT");
            Assert.Contains("앱을 올리세요", w);
            Assert.DoesNotContain("HINT", w);
            Assert.StartsWith("⚠ 앱 업데이트 필요", probe.ShortGap(Latest));
        }

        [Fact]
        public void VersionProbe_Same_NoWarning_IgnoringRevision()
        {
            var probe = new CollectorVersionProbe(true, new Version(0, 7, 11));
            Assert.Equal(string.Empty, probe.DescribeGap(new Version(0, 7, 11, 0), "HINT"));
            Assert.Equal(string.Empty, probe.ShortGap(new Version(0, 7, 11, 0)));
        }

        [Theory]
        [InlineData(true, true, true)]    // 이 PC 에 서비스가 있는데 응답 없음 → 경고
        [InlineData(false, true, false)]  // 이 PC 에 감시 서버 없음 → 앱 단독 사용, 경고 없음
        [InlineData(true, false, false)]  // 다른 PC 감시 서버 미접속 → 이 PC 서비스와 무관, 경고 없음
        public void VersionProbe_Unresponsive_OnlyWhenLocalServiceInstalled(bool service, bool isLocal, bool warns)
        {
            (string badge, string warning) = CollectorVersionProbe.Unresponsive(service, isLocal);
            Assert.Equal(warns, badge.Length > 0);
            Assert.Equal(warns, warning.Length > 0);
            if (warns) Assert.Contains("sc.exe start BODA.CMS.Collector", warning);
        }

        private static UpdateInfo Info(bool collectorMsi) => new()
        {
            CurrentVersion = new Version(0, 7, 10),
            LatestVersion = Latest,
            LatestTagName = "v0.7.11",
            CollectorDownloadUrl = collectorMsi ? "https://x/collector.msi" : string.Empty,
        };

        [Fact]
        public void UpdateWindow_Scope_DescribesEachCase()
        {
            string with = UpdateWindow.DescribeCollectorScope(new LocalCollector(true, true, new Version(0, 7, 10)), Info(true));
            Assert.Contains("함께 업데이트합니다 (v0.7.10 → v0.7.11)", with);
            Assert.Contains("appsettings.json", with);

            Assert.Contains("감시 서버 MSI가 없어",
                UpdateWindow.DescribeCollectorScope(new LocalCollector(true, true, new Version(0, 7, 10)), Info(false)));
            Assert.Contains("이미 최신",
                UpdateWindow.DescribeCollectorScope(new LocalCollector(true, true, Latest), Info(true)));
            Assert.Contains("압축본",
                UpdateWindow.DescribeCollectorScope(new LocalCollector(true, false, null), Info(true)));
            Assert.Contains("다른 PC",
                UpdateWindow.DescribeCollectorScope(LocalCollector.None, Info(true)));
        }
    }
}

using System.Windows;
using BODA.CMS.Views;
using Xunit;

namespace BODA.CMS.Tests
{
    /// <summary>로봇 뷰 배치 규칙 — 채널 하나(화면 폭 전체)는 3D | 히트맵 좌우, 채널 둘 나란히(세로로 긴 칸)는 위아래.</summary>
    public class RobotViewLayoutTests
    {
        [Theory]
        [InlineData(1860, 620, true)]   // 1920 폭 채널 하나 — 납작한 칸 → 좌우
        [InlineData(900, 620, false)]   // 1920 폭 채널 둘 나란히 — 반 폭 → 위아래
        [InlineData(1250, 900, false)]  // 2560×1400 채널 둘 — 폭은 넉넉해도 높이 대비 좁음 → 위아래
        [InlineData(2500, 700, true)]   // 2560 폭 채널 하나 → 좌우
        [InlineData(970, 300, false)]   // 폭 980 미만은 항상 위아래
        public void IsWideLayout_ByWidthAndAspect(double w, double h, bool wide)
        {
            Assert.Equal(wide, RobotStatusView.IsWideLayout(new Size(w, h)));
        }

        [Fact]
        public void SplitThreshold_FitsSixAxisHeatmapInHalf()
        {
            // 위아래 배치에서 히트맵·추세를 나란히 놓는 최소 폭의 절반에 6축 히트맵 최소 폭(라벨 64 + 32×6)이 들어가야 한다
            Assert.True(RobotStatusView.SplitInfoMinWidth / 2 >= 64 + 32 * 6);
        }
    }
}

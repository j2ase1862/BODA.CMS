using System.IO;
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

        [Fact]
        public void Viewport_RotatesWithLeftDrag_AroundYUp()
        {
            // Helix 기본값(회전 = 오른쪽 드래그, 위쪽 = Z)이면 왼쪽 드래그가 안 먹고 돌리면 로봇이 옆으로 넘어간다 — 이 장면은 Y 가 위.
            string dir = AppContext.BaseDirectory;
            while (dir is not null && !File.Exists(Path.Combine(dir, "Views", "RobotStatusView.xaml")))
                dir = Path.GetDirectoryName(dir)!;
            Assert.NotNull(dir);
            var doc = System.Xml.Linq.XDocument.Load(Path.Combine(dir, "Views", "RobotStatusView.xaml"));
            System.Xml.Linq.XElement vp = doc.Descendants().Single(e => e.Name.LocalName == "HelixViewport3D");
            Assert.Equal("0,1,0", (string?)vp.Attribute("ModelUpDirection"));
            Assert.Equal("LeftClick", (string?)vp.Attribute("RotateGesture"));
            Assert.Equal("Turntable", (string?)vp.Attribute("CameraRotationMode"));
            // XAML 에 쓴 Helix 속성은 문자열 변환기가 있는 형식이어야 한다 — ResetCameraGesture(InputGesture, 변환기 없음)를 넣었다가
            // 화면 로드 실패 → 앱이 죽었다. 그런 속성은 코드비하인드에서 설정한다.
            foreach (System.Xml.Linq.XAttribute attr in vp.Attributes().Where(a => !a.IsNamespaceDeclaration && a.Name.NamespaceName.Length == 0))
            {
                System.Reflection.FieldInfo? dpField = typeof(HelixToolkit.Wpf.HelixViewport3D).GetField(attr.Name.LocalName + "Property",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.FlattenHierarchy);
                if (dpField?.GetValue(null) is DependencyProperty dp)
                    Assert.True(dp.PropertyType == typeof(string)
                                || System.ComponentModel.TypeDescriptor.GetConverter(dp.PropertyType).CanConvertFrom(typeof(string)),
                        $"{attr.Name.LocalName} 의 형식({dp.PropertyType.Name})은 XAML 문자열로 설정할 수 없다");
            }
            // 카메라 위쪽도 Y — 모델 위쪽과 어긋나면 턴테이블이 기울어진 축으로 돈다
            System.Xml.Linq.XElement cam = doc.Descendants().Single(e => e.Name.LocalName == "PerspectiveCamera");
            Assert.Equal("0,1,0", (string?)cam.Attribute("UpDirection"));
        }
    }
}

using System.Windows.Media;

namespace BODA.CMS.Mvvm
{
    /// <summary>
    /// 라이트 테마 상태 색 팔레트(흰 바탕 대비 확보 — 진한 채도) — 상태 브러시는 코드(ViewModel)에서 지정되므로 여기 한 곳에 모은다.
    /// Themes/Theme.xaml 의 상태 관련 값과 일치. 브러시는 Freeze — 드라이버 스레드에서
    /// 만들어 UI 로 넘겨도 안전하다.
    /// </summary>
    public static class Theme
    {
        /// <summary>정상/수신 중 (초록)</summary>
        public static readonly Brush Ok = Freeze("#1E8A4C");
        /// <summary>주의/연결 중 (주황)</summary>
        public static readonly Brush Warn = Freeze("#B26B00");
        /// <summary>이상/실패 (빨강)</summary>
        public static readonly Brush Bad = Freeze("#C8372D");
        /// <summary>대기/보조 (회색)</summary>
        public static readonly Brush Muted = Freeze("#6B7785");

        private static SolidColorBrush Freeze(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }
    }
}

using System;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace BODA.CMS.Services
{
    /// <summary>
    /// 이 PC 의 감시 서버(Collector) 설치 상태 — 인앱 업데이트가 감시 서버 MSI 를 함께 올릴지 정하는 근거.
    ///
    /// ServiceInstalled: Windows 서비스 BODA.CMS.Collector 가 등록돼 있다 (MSI·install-service.ps1 어느 쪽이든).
    /// MsiInstalled/MsiVersion: 감시 서버 MSI 제품이 설치돼 있다 (UpgradeCode 로 조회 — 통합 설치 번들도 같은 MSI 를 쓴다).
    /// 함께 업데이트는 MSI 로 설치된 경우만 — 압축본(xcopy)+install-service.ps1 로 깐 서비스에 MSI 를 얹으면
    /// 서비스 이름이 충돌해 설치가 실패하거나 두 벌이 생긴다.
    /// </summary>
    public sealed record LocalCollector(bool ServiceInstalled, bool MsiInstalled, Version? MsiVersion)
    {
        public const string ServiceName = "BODA.CMS.Collector";
        /// <summary>installer/Collector.wxs 의 UpgradeCode — 절대 바꾸지 않는 값.</summary>
        public const string UpgradeCode = "{1E745A39-B36D-4C4F-8D8B-4CD187162E24}";

        public static readonly LocalCollector None = new(false, false, null);

        /// <summary>
        /// 함께 업데이트할 대상인가 — MSI 로 설치돼 있고, 설치 버전이 릴리스보다 낮거나 읽을 수 없을 때.
        /// 같은 버전 재설치는 하지 않는다 (MajorUpgrade 는 같은 버전을 다른 제품으로 보지 않는다).
        /// </summary>
        public bool NeedsUpdate(Version latest) =>
            MsiInstalled && (MsiVersion is null || Normalize(MsiVersion) < Normalize(latest));

        /// <summary>Major.Minor.Build 만 비교 — Version(0,7,10) 과 Version(0,7,10,0) 이 다르게 비교되는 것을 막는다.</summary>
        internal static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));

        /// <summary>레지스트리·Windows Installer 조회. 실패는 예외 없이 "없음"으로.</summary>
        public static LocalCollector Detect()
        {
            bool service = false;
            try
            {
                using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + ServiceName);
                service = key is not null;
            }
            catch { /* 권한·레지스트리 오류는 "없음" */ }

            bool msi = false;
            Version? version = null;
            try
            {
                var productCode = new StringBuilder(39);
                if (MsiEnumRelatedProducts(UpgradeCode, 0, 0, productCode) == 0)
                {
                    msi = true;
                    var buf = new StringBuilder(64);
                    int len = buf.Capacity;
                    if (MsiGetProductInfo(productCode.ToString(), "VersionString", buf, ref len) == 0
                        && Version.TryParse(buf.ToString(), out Version? parsed))
                        version = parsed;
                }
            }
            catch { /* msi.dll 조회 실패는 "MSI 없음" */ }

            return new LocalCollector(service, msi, version);
        }

        [DllImport("msi.dll", CharSet = CharSet.Unicode)]
        private static extern uint MsiEnumRelatedProducts(string lpUpgradeCode, uint dwReserved, uint iProductIndex, StringBuilder lpProductBuf);

        [DllImport("msi.dll", CharSet = CharSet.Unicode)]
        private static extern uint MsiGetProductInfo(string szProduct, string szProperty, StringBuilder lpValueBuf, ref int pcchValueBuf);
    }
}

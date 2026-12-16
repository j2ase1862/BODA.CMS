using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using BODA.CMS.Services;

namespace BODA.CMS.Views
{
    /// <summary>
    /// 인앱 업데이트 창 (2단계). 흐름: [지금 설치] → MSI 다운로드(진행률) → SHA-256 검증 → UAC 부트스트랩 기동
    /// → 앱 종료(부트스트랩이 설치 후 재실행). 실패·거부는 상태문구로 알리고 버튼을 되살린다.
    /// 이 PC 에 MSI 로 설치된 감시 서버가 릴리스보다 낮으면 collector MSI 도 받아 같은 부트스트랩에서 설치한다.
    /// </summary>
    public partial class UpdateWindow : Window
    {
        private readonly UpdateInfo _info;
        private readonly UpdateInstallService _installer;
        private readonly bool _withApp;       // 모니터 앱도 새 버전 — 설치 후 앱 종료·재실행
        private readonly bool _withCollector; // 이 PC 감시 서버(MSI)도 올린다
        private bool CanInstall => _withApp || _withCollector;
        private CancellationTokenSource? _cts;

        public UpdateWindow(UpdateInfo info, string currentVersionText, UpdateInstallService installer, LocalCollector localCollector)
        {
            InitializeComponent();
            _info = info;
            _installer = installer;
            _withApp = info.IsUpdateAvailable && !string.IsNullOrEmpty(info.DownloadUrl);
            _withCollector = localCollector.NeedsUpdate(info.LatestVersion) && info.HasCollectorMsi;
            CollectorNote.Text = DescribeCollectorScope(localCollector, info);
            CollectorNote.Foreground = (System.Windows.Media.Brush)FindResource(_withCollector ? "TextBrush" : "MutedBrush");
            if (_withCollector) CollectorNote.FontWeight = FontWeights.SemiBold;

            string published = info.PublishedAt > DateTime.MinValue ? $"   ·   게시 {info.PublishedAt.ToLocalTime():yyyy-MM-dd}" : string.Empty;
            if (info.IsUpdateAvailable)
            {
                Headline.Text = $"새 버전 {info.LatestTagName} 이 출시되었습니다.";
                VersionLine.Text = $"현재 버전 {currentVersionText}  →  최신 버전 {info.LatestTagName}" + published;
            }
            else
            {
                // 앱은 최신, 이 PC 감시 서버만 뒤처짐 — 예: 감시 서버 함께 업데이트 기능이 없던 버전의 앱으로 업데이트한 경우.
                string from = localCollector.MsiVersion is null ? "이전 버전" : "v" + localCollector.MsiVersion.ToString(3);
                Headline.Text = $"이 PC의 감시 서버를 {info.LatestTagName} 으로 업데이트합니다.";
                VersionLine.Text = $"감시 서버 {from}  →  {info.LatestTagName}   ·   모니터 앱은 최신({currentVersionText})" + published;
            }
            // Markdown 제목 기호만 걷어낸 plain text
            Notes.Text = Regex.Replace(info.ReleaseNotes.Trim(), @"^#+\s*", "", RegexOptions.Multiline);

            if (!CanInstall)
            {
                InstallButton.IsEnabled = false;
                InstallButton.ToolTip = "이 릴리스에는 모니터 앱 MSI가 없습니다 — 다운로드 페이지에서 받으세요.";
            }
            if (UpdateInstallService.IsDryRun) Status.Text = "검증 모드(DRYRUN): 설치는 건너뛰고 다운로드·검증·재실행만 수행합니다.";
            Closing += (_, _) => _cts?.Cancel();
        }

        private async void OnInstallClick(object sender, RoutedEventArgs e)
        {
            SetBusy(true);
            Progress.Visibility = Visibility.Visible;
            _cts = new CancellationTokenSource();

            UpdateDownloadResult? download = null;
            if (_withApp)
            {
                download = await DownloadStepAsync(_info, "모니터 앱");
                if (download is null) return;
            }
            UpdateDownloadResult? collector = null;
            if (_withCollector)
            {
                collector = await DownloadStepAsync(_info.ForCollectorMsi(), "감시 서버");
                if (collector is null) return;
            }

            Progress.IsIndeterminate = false;
            Progress.Value = 100;
            Status.Text = "무결성 확인 완료. 관리자 권한 승인 후 설치가 시작됩니다…";
            UpdateInstallLaunchResult launch = _installer.LaunchInstaller(download?.FilePath, collector?.FilePath);
            if (!launch.Success)
            {
                Status.Text = launch.Error + (launch.UserDeclined ? " 다시 시도하려면 [지금 설치]를 누르세요." : $" (로그: {launch.LogPath})");
                SetBusy(false);
                return;
            }

            if (!_withApp)
            {
                // 감시 서버만 — 앱은 그대로. 서비스 재시작까지 수십 초.
                Progress.Visibility = Visibility.Collapsed;
                Status.Text = "감시 서버 설치를 시작했습니다. 1분쯤 뒤 감시 서버가 새 버전으로 다시 시작됩니다"
                    + $" (결과 로그: {launch.LogPath}).";
                InstallButton.IsEnabled = false;
                PageButton.IsEnabled = true;
                LaterButton.Content = "닫기";
                return;
            }

            // 부트스트랩이 이 프로세스의 종료를 기다린다 — 설치 후 자동 재실행.
            Status.Text = "설치 프로그램을 시작했습니다. 앱을 종료합니다 — 설치가 끝나면 자동으로 다시 실행됩니다.";
            await System.Threading.Tasks.Task.Delay(800);
            Application.Current.Shutdown();
        }

        /// <summary>한 파일 다운로드·검증 — 실패·취소면 상태문구를 남기고 버튼을 되살린 뒤 null.</summary>
        private async System.Threading.Tasks.Task<UpdateDownloadResult?> DownloadStepAsync(UpdateInfo asset, string label)
        {
            Status.Text = $"{label} 다운로드 중… {asset.DownloadFileName}";
            var progress = new Progress<UpdateDownloadProgress>(p =>
            {
                if (p.TotalBytes > 0)
                {
                    Progress.IsIndeterminate = false;
                    Progress.Value = 100.0 * p.BytesReceived / p.TotalBytes;
                    Status.Text = $"{label} 다운로드 중… {p.BytesReceived / 1048576.0:0.0} / {p.TotalBytes / 1048576.0:0.0} MB";
                }
                else
                {
                    Progress.IsIndeterminate = true;
                    Status.Text = $"{label} 다운로드 중… {p.BytesReceived / 1048576.0:0.0} MB";
                }
            });

            UpdateDownloadResult result;
            try { result = await _installer.DownloadAsync(asset, progress, _cts!.Token); }
            catch (OperationCanceledException) { Status.Text = "다운로드를 취소했습니다."; SetBusy(false); return null; }

            if (!result.Success)
            {
                Status.Text = $"{label}: {result.Error}";
                Progress.Visibility = Visibility.Collapsed;
                SetBusy(false);
                return null;
            }
            return result;
        }

        /// <summary>감시 서버가 이번 설치에 포함되는지 한 문장으로.</summary>
        internal static string DescribeCollectorScope(LocalCollector local, UpdateInfo info)
        {
            if (local.NeedsUpdate(info.LatestVersion))
            {
                string from = local.MsiVersion is null ? "현재 버전" : "v" + local.MsiVersion.ToString(3);
                return info.HasCollectorMsi
                    ? $"이 PC의 감시 서버도 함께 업데이트합니다 ({from} → {info.LatestTagName}). 설치 중 감시 서버가 잠시 멈췄다가 다시 시작되며, 설정 파일(appsettings.json)은 그대로 유지됩니다."
                    : "이 릴리스에는 감시 서버 MSI가 없어 감시 서버는 함께 업데이트하지 않습니다 — 다운로드 페이지에서 확인하세요.";
            }
            if (local.MsiInstalled)
                return $"이 PC의 감시 서버는 이미 최신입니다 ({(local.MsiVersion is null ? "버전 확인 불가" : "v" + local.MsiVersion.ToString(3))}).";
            if (local.ServiceInstalled)
                return "이 PC의 감시 서버는 MSI가 아닌 압축본으로 설치되어 함께 업데이트하지 않습니다 — 릴리스의 collector zip으로 파일을 교체하세요.";
            return "이 PC에는 감시 서버가 없습니다. 감시 서버가 다른 PC에 있으면 그 PC에서 collector MSI로 업데이트하세요.";
        }

        private void SetBusy(bool busy)
        {
            InstallButton.IsEnabled = !busy && CanInstall;
            PageButton.IsEnabled = !busy;
            LaterButton.Content = busy ? "취소" : "나중에";
        }

        private void OnLaterClick(object sender, RoutedEventArgs e)
        {
            if (_cts is { IsCancellationRequested: false } && LaterButton.Content as string == "취소") { _cts.Cancel(); return; }
            Close();
        }

        private void OnPageClick(object sender, RoutedEventArgs e)
        {
            try
            {
                System.Diagnostics.Process.Start(
                    new System.Diagnostics.ProcessStartInfo(_info.ReleaseUrl) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Status.Text = "브라우저 열기 실패: " + ex.GetBaseException().Message;
            }
        }
    }
}

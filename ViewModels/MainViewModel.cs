using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using BODA.CMS.Analytics;
using BODA.CMS.Core.Licensing;
using BODA.CMS.Core.Telemetry;
using BODA.CMS.Mvvm;
using BODA.CMS.Comms;

namespace BODA.CMS.ViewModels
{
    /// <summary>
    /// 메인 화면 상태: 연결 프로브 카드 + 텔레메트리 소스 카드 목록 + 로그.
    ///
    /// 벤더 격리(ROADMAP §3): 이 클래스는 <see cref="IRobotTelemetrySource"/> 계약에만 의존한다.
    /// 어떤 드라이버를 띄울지는 컴포지션 루트(MainWindow.xaml.cs)가 주입 — 여기에 벤더 분기 금지.
    /// </summary>
    public class MainViewModel : ViewModelBase
    {
        private readonly ModbusConnectionService _probe;
        private readonly StringBuilder _log = new();

        private string _ipAddress = "192.168.137.100"; // 두산 기본 IP. 실제 컨트롤러 IP로 변경
        private string _port = "502";
        private string _statusMessage = "대기 중";
        private Brush _statusBrush = Theme.Muted;
        private bool _isConnected;
        private string _logText = string.Empty;

        private VendorDescriptor _selectedVendor;
        private readonly LicenseStatus _license;
        private readonly Services.CollectorSync? _collectorSync;
        private readonly Services.GitHubUpdateService? _updateChecker;
        private Services.UpdateInfo? _latestUpdate;
        private readonly Func<Services.LocalCollector> _detectLocalCollector;
        private Services.LocalCollector _localCollector = Services.LocalCollector.None;
        private string _collectorVersionWarning = string.Empty;
        private string _collectorVersionBadge = string.Empty;

        public MainViewModel(ModbusConnectionService probeConnection, IReadOnlyList<VendorDescriptor> vendors,
            LicenseStatus? license = null, Services.CollectorSync? collectorSync = null,
            Services.GitHubUpdateService? updateChecker = null,
            Func<Services.LocalCollector>? detectLocalCollector = null)
        {
            _collectorSync = collectorSync;
            _updateChecker = updateChecker;
            _detectLocalCollector = detectLocalCollector ?? (() => Services.LocalCollector.None);
            if (vendors.Count == 0) throw new ArgumentException("벤더 카탈로그가 비어 있습니다.", nameof(vendors));

            _probe = probeConnection;
            Vendors = vendors;
            _license = license ?? new LicenseStatus(LicenseMode.Trial, null, "평가판");
            ConnectCommand = new AsyncRelayCommand(ToggleConnectionAsync);

            _selectedVendor = vendors[0];
            LoadSources(_selectedVendor);
            AppendLog(_license.Description);
        }

        // ── 인앱 업데이트 알림 (1단계: 조회·비교·안내만, 설치는 사용자가 브라우저로) ──────────────

        /// <summary>마지막 조회 결과. null = 아직 조회 전이거나 실패.</summary>
        public Services.UpdateInfo? LatestUpdate
        {
            get => _latestUpdate;
            private set
            {
                if (!SetProperty(ref _latestUpdate, value)) return;
                RaiseUpdateState();
            }
        }

        public bool IsUpdateAvailable => _latestUpdate?.IsUpdateAvailable == true;

        /// <summary>이 PC 감시 서버(MSI 설치)가 최신 릴리스보다 낮아 함께/단독 업데이트할 수 있다.</summary>
        public bool IsCollectorUpdateAvailable =>
            _latestUpdate is { HasCollectorMsi: true } u && _localCollector.NeedsUpdate(u.LatestVersion);

        public bool IsAnyUpdateAvailable => IsUpdateAvailable || IsCollectorUpdateAvailable;

        /// <summary>이 PC 감시 서버 설치 상태 — 업데이트 창이 함께 설치 여부를 정할 때 쓴다.</summary>
        public Services.LocalCollector LocalCollectorState => _localCollector;

        /// <summary>헤더 버튼 문구 — 새 버전이 있으면 배지처럼 버전을 노출. 앱은 최신이고 감시 서버만 뒤처지면 그쪽을 알린다.</summary>
        public string UpdateButtonText =>
            IsUpdateAvailable ? $"새 버전 {_latestUpdate!.LatestTagName}"
            : IsCollectorUpdateAvailable ? $"감시 서버 업데이트 {_latestUpdate!.LatestTagName}"
            : "업데이트 확인";

        /// <summary>감시 서버와 앱 버전이 다를 때의 경고 — 빈 문자열이면 헤더에 표시하지 않는다.</summary>
        public string CollectorVersionWarning
        {
            get => _collectorVersionWarning;
            private set => SetProperty(ref _collectorVersionWarning, value);
        }

        /// <summary>헤더 배지 문구 (예: "⚠ 감시 서버 v0.7.10 — 업데이트 필요"). 전체 설명은 <see cref="CollectorVersionWarning"/>.</summary>
        public string CollectorVersionBadge
        {
            get => _collectorVersionBadge;
            private set => SetProperty(ref _collectorVersionBadge, value);
        }

        private void RaiseUpdateState()
        {
            OnPropertyChanged(nameof(IsUpdateAvailable));
            OnPropertyChanged(nameof(IsCollectorUpdateAvailable));
            OnPropertyChanged(nameof(IsAnyUpdateAvailable));
            OnPropertyChanged(nameof(UpdateButtonText));
        }

        /// <summary>이 PC 감시 서버 설치 상태를 다시 읽는다 (업데이트 조회 직전·업데이트 창 열기 직전).</summary>
        public void RefreshLocalCollector()
        {
            _localCollector = _detectLocalCollector();
            RaiseUpdateState();
        }

        /// <summary>
        /// 감시 서버 버전을 앱 버전과 비교해 <see cref="CollectorVersionWarning"/> 을 갱신한다.
        /// 감시 서버가 없거나 꺼져 있으면 경고 없음(이 앱 단독 사용도 정상).
        /// </summary>
        public async Task CheckCollectorVersionAsync()
        {
            if (_collectorSync is null) return;
            Services.CollectorVersionProbe probe = await _collectorSync.GetVersionAsync();
            Version app = _updateChecker?.CurrentVersion ?? Services.GitHubUpdateService.ResolveCurrentVersion();
            string hint = !_collectorSync.IsLocal
                ? $"감시 서버 PC({_collectorSync.BaseUrl})에서 collector MSI로 업데이트하세요."
                : _localCollector.MsiInstalled
                    ? "헤더의 업데이트 버튼으로 이 PC의 감시 서버를 올릴 수 있습니다."
                    : "릴리스의 collector zip으로 감시 서버 파일을 교체하세요.";
            string warning = probe.DescribeGap(app, hint);
            string badge = probe.ShortGap(app);
            if (!probe.Reachable)
                (badge, warning) = Services.CollectorVersionProbe.Unresponsive(_localCollector.ServiceInstalled, _collectorSync.IsLocal);
            if (warning.Length > 0 && warning != CollectorVersionWarning) AppendLogSafe(warning);
            CollectorVersionWarning = warning;
            CollectorVersionBadge = badge;
        }

        public string CurrentVersionText => "v" + (_updateChecker?.CurrentVersion ?? Services.GitHubUpdateService.ResolveCurrentVersion());

        /// <summary>
        /// 최신 릴리스를 조회해 <see cref="LatestUpdate"/> 를 갱신한다. 실패는 null 반환(예외 없음).
        /// silent = 앱 시작 시 자동 조회 — 새 버전이 있을 때만 로그 한 줄. 사용자 명시 확인은 호출 측이 결과를 다이얼로그로.
        /// </summary>
        public async Task<Services.UpdateInfo?> CheckForUpdatesAsync(bool silent, System.Threading.CancellationToken ct = default)
        {
            if (_updateChecker is null) return null;
            RefreshLocalCollector();
            Services.UpdateInfo? info = await _updateChecker.CheckAsync(ct);
            if (info is not null) LatestUpdate = info;
            if (info is null && !silent) AppendLog("업데이트 정보를 가져올 수 없습니다 (네트워크 또는 GitHub 접근 확인).");
            else if (info is not null && info.IsUpdateAvailable)
                AppendLog($"새 버전 {info.LatestTagName} 출시 (현재 {CurrentVersionText}) — 헤더의 '새 버전' 버튼으로 다운로드 페이지를 엽니다.");
            else if (info is not null && IsCollectorUpdateAvailable)
                AppendLog($"이 PC의 감시 서버가 {info.LatestTagName} 보다 낮습니다 — 헤더의 '감시 서버 업데이트' 버튼으로 올리세요.");
            else if (info is not null && !silent) AppendLog($"이미 최신 버전입니다 ({CurrentVersionText}).");
            return info;
        }

        /// <summary>제조사 카탈로그 — 컴포지션 루트가 등록. 새 벤더 = 드라이버 구현 + 카탈로그 1항목.</summary>
        public IReadOnlyList<VendorDescriptor> Vendors { get; }

        /// <summary>선택된 제조사. 변경 시 실행 중인 카드를 정리하고 해당 벤더의 채널 카드로 교체한다.</summary>
        public VendorDescriptor SelectedVendor
        {
            get => _selectedVendor;
            set
            {
                if (value is null || !SetProperty(ref _selectedVendor, value)) return;
                _ = SwitchVendorAsync(value);
            }
        }

        /// <summary>채널 카드 목록 — XAML ItemsControl이 그대로 렌더.</summary>
        public ObservableCollection<TelemetrySourceViewModel> Sources { get; } = new();

        /// <summary>CBM 알림 리스트 (최신이 위, 최대 100건).</summary>
        public ObservableCollection<AlertItem> Alerts { get; } = new();

        // ⚠️ 드라이버 스레드에서 호출 → UI 스레드로 마샬링.
        private void OnCbmAlert(string cardTitle, CbmAlert alert)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null) return;
            dispatcher.BeginInvoke(() =>
            {
                Brush brush = alert.Severity switch
                {
                    CbmSeverity.Alarm => Theme.Bad,
                    CbmSeverity.Warning => Theme.Warn,
                    _ => Theme.Ok,
                };
                Alerts.Insert(0, new AlertItem($"[{DateTime.Now:HH:mm:ss}] [{cardTitle}] {alert.Message}", brush));
                while (Alerts.Count > 100) Alerts.RemoveAt(Alerts.Count - 1);
                AppendLog($"CBM {alert.Severity}: [{cardTitle}] {alert.Message}");
            });
        }

        private async Task SwitchVendorAsync(VendorDescriptor vendor)
        {
            try
            {
                // 이전 벤더의 소스를 정지·해제한 뒤 교체 (실행 중 전환 안전).
                foreach (TelemetrySourceViewModel s in Sources)
                {
                    await s.StopAsync();
                    await s.Source.DisposeAsync();
                    s.Cleanup();
                }
                Sources.Clear();
                LoadSources(vendor);
                AppendLog($"제조사 전환: {vendor.DisplayName} — 채널 {Sources.Count}개 로드.");
                await SyncCollectorAsync(vendor);
            }
            catch (Exception ex)
            {
                AppendLog("제조사 전환 실패: " + ex.GetBaseException().Message);
            }
        }

        private void LoadSources(VendorDescriptor vendor)
        {
            foreach (IRobotTelemetrySource source in vendor.CreateSources())
                Sources.Add(new TelemetrySourceViewModel(source, () => IpAddress, AppendLogSafe, OnCbmAlert,
                    canUseTier: _license.AllowsChannel));
        }

        public string IpAddress { get => _ipAddress; set => SetProperty(ref _ipAddress, value); }
        public string Port { get => _port; set => SetProperty(ref _port, value); }
        public string StatusMessage { get => _statusMessage; set => SetProperty(ref _statusMessage, value); }
        public Brush StatusBrush { get => _statusBrush; set => SetProperty(ref _statusBrush, value); }
        public string LogText { get => _logText; set => SetProperty(ref _logText, value); }

        public bool IsConnected
        {
            get => _isConnected;
            set { if (SetProperty(ref _isConnected, value)) OnPropertyChanged(nameof(ConnectButtonText)); }
        }

        public string ConnectButtonText => IsConnected ? "연결 해제" : "연결";

        public AsyncRelayCommand ConnectCommand { get; }

        // ── 연결 프로브: TCP/Modbus 링크 테스트 (시험 읽기 포함) ──
        private async Task ToggleConnectionAsync()
        {
            if (IsConnected)
            {
                // 프로브 세션을 공유하는 소스가 있을 수 있으니 실행 중인 카드를 먼저 정리.
                foreach (TelemetrySourceViewModel s in Sources)
                    await s.StopAsync();

                _probe.Disconnect();
                IsConnected = false;
                SetStatus("연결 해제됨", Theme.Muted);
                AppendLog("연결을 해제했습니다.");
                return;
            }

            if (string.IsNullOrWhiteSpace(IpAddress))
            {
                SetStatus("IP 주소를 입력하세요", Theme.Bad);
                return;
            }
            if (!int.TryParse(Port, out int port) || port < 1 || port > 65535)
            {
                SetStatus("포트 값이 올바르지 않습니다", Theme.Bad);
                return;
            }

            try
            {
                SetStatus("연결 중...", Theme.Warn);
                AppendLog($"연결 시도: {IpAddress.Trim()}:{port}");

                await _probe.ConnectAsync(IpAddress.Trim(), port);

                IsConnected = true;
                SetStatus("연결 성공", Theme.Ok);
                AppendLog("TCP 연결 성공.");
                await SyncCollectorAsync(SelectedVendor); // IP가 확정된 시점 — 감시 서버에도 반영

                // 시험 읽기(선택): 홀딩 레지스터 40001~ 4개. 실패해도 연결은 정상일 수 있음.
                try
                {
                    ushort[] regs = await _probe.TryReadHoldingAsync(unitId: 1, start: 0, count: 4);
                    AppendLog("시험 읽기 성공 (40001~): " + string.Join(", ", regs));
                }
                catch (Exception readEx)
                {
                    AppendLog("시험 읽기 실패 (TCP 연결은 정상): " + readEx.GetBaseException().Message);
                    AppendLog("→ UnitId(0/1/255)나 주소 범위를 조정해 보세요.");
                }
            }
            catch (Exception ex)
            {
                IsConnected = false;
                SetStatus("연결 실패", Theme.Bad);
                AppendLog("연결 실패: " + ex.GetBaseException().Message);
            }
        }

        /// <summary>재학습으로 models\ 가 교체된 뒤 전 카드의 ML 모델을 다시 로드 (앱 재시작 불필요).</summary>
        public void ReloadMlModels()
        {
            foreach (TelemetrySourceViewModel s in Sources)
                s.ReloadMlModel();
            AppendLogSafe($"재학습된 ML 모델을 다시 로드했습니다 — 채널 카드 {Sources.Count}개.");
        }

        /// <summary>선택한 제조사/IP를 감시 서버(웹 대시보드)에 최선 노력으로 반영 — 결과는 로그로만.</summary>
        private async Task SyncCollectorAsync(VendorDescriptor vendor)
        {
            if (_collectorSync is null) return;
            string result = await _collectorSync.TrySyncAsync(vendor.VendorId, IpAddress.Trim());
            AppendLogSafe(result);
            await CheckCollectorVersionAsync();
        }

        private void SetStatus(string message, Brush brush)
        {
            StatusMessage = message;
            StatusBrush = brush;
        }

        private void AppendLog(string line)
        {
            _log.AppendLine($"[{DateTime.Now:HH:mm:ss}] {line}");
            LogText = _log.ToString();
        }

        // 드라이버 스레드에서 올라오는 통지도 받으므로 UI 스레드로 마샬링.
        private void AppendLogSafe(string line)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess()) AppendLog(line);
            else dispatcher.BeginInvoke(() => AppendLog(line));
        }
    }
}

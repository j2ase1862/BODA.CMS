using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace BODA.CMS.Services
{
    public readonly record struct UpdateDownloadProgress(long BytesReceived, long TotalBytes);

    public sealed record UpdateDownloadResult(bool Success, string FilePath, string Error)
    {
        public static UpdateDownloadResult Ok(string path) => new(true, path, string.Empty);
        public static UpdateDownloadResult Fail(string error) => new(false, string.Empty, error);
    }

    public sealed record UpdateInstallLaunchResult(bool Success, bool UserDeclined, string Error, string LogPath);

    /// <summary>
    /// 인앱 업데이트 설치기 (2단계). 모니터 앱 MSI(BODA.CMS-app-*.msi)를 내려받아 SHA-256 을 검증하고,
    /// 관리자 권한(UAC) 부트스트랩 PowerShell 스크립트에 설치를 위임한다. 호출 측은 성공 반환 직후 앱을 종료해야 한다.
    ///
    /// 부트스트랩이 하는 일: ① 앱 프로세스 종료 대기(최대 60s, files-in-use 방지) ② msiexec /i /passive /norestart
    /// (MSI 로그 동봉) ③ 성공(0/3010)이면 MSI 삭제 ④ 완료 표시 파일 기록 ⑤ 전 과정을 ProgramData\BODA\CMS\update-bootstrap.log 에 기록.
    ///
    /// 앱 재실행은 관리자 권한 부트스트랩이 하지 않는다 — v0.7.11 까지는 explorer.exe 경유로 띄웠는데 현장 PC 에서
    /// 상승 권한이 그대로 넘어가, 재실행된 앱의 [웹 대시보드]가 브라우저(일반 권한으로 이미 떠 있는 Chrome/Edge)에
    /// 넘기지 못하고 조용히 실패했다. 이제 앱이 종료 직전 **일반 권한** 감시 프로세스(<see cref="BuildRelaunchScript"/>)를
    /// 띄워 두고, 그 프로세스가 완료 표시를 보면 앱을 띄운다 — 재실행된 앱은 사용자가 직접 연 것과 같은 권한이다.
    ///
    /// 감시 서버(Collector): 이 PC 에 MSI 로 설치돼 있고 릴리스보다 낮으면(<see cref="LocalCollector.NeedsUpdate"/>)
    /// 호출 측이 collector MSI 도 내려받아 넘긴다 — 부트스트랩이 앱 다음에 설치하고, 서비스 정지·교체·재시작은
    /// MSI(ServiceControl)가, 설정 파일 보존은 NeverOverwrite 가 맡는다. 다른 PC 의 감시 서버는 건드리지 않는다
    /// (앱은 /api/version 으로 버전 차이만 경고).
    ///
    /// 검증용: 환경변수 BODA_CMS_UPDATE_DRYRUN=1 이면 UAC·msiexec 없이 부트스트랩을 돌려
    /// 다운로드→검증→종료 대기→재실행 경로만 재현한다.
    /// </summary>
    public sealed class UpdateInstallService : IDisposable
    {
        public const string DryRunEnv = "BODA_CMS_UPDATE_DRYRUN";
        private const int ErrorCancelled = 1223; // UAC 거부

        private readonly HttpClient _http;
        private readonly bool _ownsHttp;
        private bool _disposed;

        public string DownloadDir { get; }
        public string LogPath { get; }

        public UpdateInstallService() : this(null, null) { }

        /// <summary>테스트 친화 ctor — HttpClient / 다운로드 폴더 주입.</summary>
        public UpdateInstallService(HttpClient? httpClient, string? downloadDir)
        {
            _ownsHttp = httpClient is null;
            _http = httpClient ?? BuildClient();
            DownloadDir = downloadDir ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BODA", "CMS", "updates");
            LogPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "BODA", "CMS", "update-bootstrap.log");
        }

        private static HttpClient BuildClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) }; // 대용량·저속 회선 — 진행률로 사용자 확인
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("BODA.CMS",
                GitHubUpdateService.ResolveCurrentVersion().ToString()));
            return client;
        }

        public static bool IsDryRun =>
            string.Equals(Environment.GetEnvironmentVariable(DryRunEnv), "1", StringComparison.Ordinal);

        /// <summary>
        /// MSI 를 스트리밍 다운로드(.part → 완료 시 rename)하고 SHA-256(제공 시)을 검증한다.
        /// 이미 검증된 동일 파일이 있으면 즉시 성공. 실패는 결과 객체로(취소는 OperationCanceledException 전파).
        /// </summary>
        public async Task<UpdateDownloadResult> DownloadAsync(UpdateInfo info,
            IProgress<UpdateDownloadProgress>? progress = null, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(info.DownloadUrl) || string.IsNullOrEmpty(info.DownloadFileName))
                return UpdateDownloadResult.Fail("릴리스에 모니터 앱 MSI(BODA.CMS-app-*.msi)가 없습니다.");
            if (!info.DownloadFileName.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)
                || info.DownloadFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return UpdateDownloadResult.Fail("자산 파일명이 올바르지 않습니다: " + info.DownloadFileName);

            try
            {
                Directory.CreateDirectory(DownloadDir);
                string target = Path.Combine(DownloadDir, info.DownloadFileName);
                string part = target + ".part";

                if (File.Exists(target) && Verify(target, info))
                {
                    progress?.Report(new UpdateDownloadProgress(new FileInfo(target).Length, new FileInfo(target).Length));
                    return UpdateDownloadResult.Ok(target);
                }
                File.Delete(part);

                using (HttpResponseMessage response = await _http.GetAsync(info.DownloadUrl,
                           HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode)
                        return UpdateDownloadResult.Fail($"다운로드 실패: HTTP {(int)response.StatusCode}");

                    long total = response.Content.Headers.ContentLength ?? info.DownloadSizeBytes;
                    await using Stream src = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
                    {
                        var buffer = new byte[1 << 16];
                        long received = 0;
                        int n;
                        while ((n = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                        {
                            await dst.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                            received += n;
                            progress?.Report(new UpdateDownloadProgress(received, total));
                        }
                    }
                }

                if (!Verify(part, info))
                {
                    File.Delete(part);
                    return UpdateDownloadResult.Fail("다운로드한 파일의 무결성 검증(SHA-256/크기)에 실패했습니다. 다시 시도해 주세요.");
                }
                File.Move(part, target, overwrite: true);
                return UpdateDownloadResult.Ok(target);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return UpdateDownloadResult.Fail("다운로드 실패: " + ex.GetBaseException().Message);
            }
        }

        /// <summary>SHA-256 이 있으면 해시 일치, 없으면 크기 일치(크기도 없으면 존재)로 판정.</summary>
        internal static bool Verify(string path, UpdateInfo info)
        {
            if (!File.Exists(path)) return false;
            if (!string.IsNullOrEmpty(info.DownloadSha256))
                return string.Equals(ComputeSha256(path), info.DownloadSha256, StringComparison.OrdinalIgnoreCase);
            if (info.DownloadSizeBytes > 0) return new FileInfo(path).Length == info.DownloadSizeBytes;
            return new FileInfo(path).Length > 0;
        }

        internal static string ComputeSha256(string path)
        {
            using FileStream fs = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        }

        /// <summary>
        /// 관리자 권한 부트스트랩을 띄운다. 앱 MSI(msiPath)가 있으면 성공 반환 직후 호출 측이 앱을 종료해야 설치가 진행된다.
        /// 감시 서버만 올릴 때(msiPath=null)는 앱을 닫지 않는다. UAC 거부는 UserDeclined=true 로 구분.
        /// </summary>
        public UpdateInstallLaunchResult LaunchInstaller(string? msiPath, string? collectorMsiPath = null)
        {
            bool dryRun = IsDryRun;
            try
            {
                if (msiPath is null && collectorMsiPath is null) return new(false, false, "설치할 MSI 가 없습니다.", LogPath);
                if (msiPath is not null && !File.Exists(msiPath)) return new(false, false, "MSI 파일이 없습니다: " + msiPath, LogPath);
                if (collectorMsiPath is not null && !File.Exists(collectorMsiPath))
                    return new(false, false, "감시 서버 MSI 파일이 없습니다: " + collectorMsiPath, LogPath);
                Directory.CreateDirectory(DownloadDir);
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                string scriptPath = Path.Combine(DownloadDir, "update-bootstrap.ps1");
                File.WriteAllText(scriptPath, BuildBootstrapScript(), new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

                string exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "BODA.CMS.exe");
                string donePath = Path.Combine(DownloadDir, DoneFileName);
                File.Delete(donePath); // 지난 업데이트의 표시가 남아 있으면 감시 프로세스가 설치 전에 앱을 띄운다
                string args = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\" " +
                              $"-AppPid {Environment.ProcessId} -Exe \"{exe}\" -Log \"{LogPath}\" -Done \"{donePath}\"" +
                              (msiPath is null ? string.Empty : $" -Msi \"{msiPath}\"") +
                              (collectorMsiPath is null ? string.Empty : $" -CollectorMsi \"{collectorMsiPath}\"") +
                              (dryRun ? " -DryRun" : string.Empty);
                var psi = new ProcessStartInfo("powershell.exe", args)
                {
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    Verb = dryRun ? string.Empty : "runas", // UAC 상승 — 거부 시 Win32Exception(1223)
                };
                Process.Start(psi);

                // 앱도 설치하면(앱 종료) 일반 권한 감시 프로세스가 설치 완료 후 앱을 다시 띄운다.
                // 부트스트랩이 시작된 뒤에 띄운다 — UAC 거부면 여기까지 오지 않아 감시 프로세스가 남지 않는다.
                if (msiPath is not null) StartRelaunchWatcher(exe, donePath);
                return new(true, false, string.Empty, LogPath);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
            {
                return new(false, true, "관리자 권한 승인이 취소되었습니다.", LogPath);
            }
            catch (Exception ex)
            {
                return new(false, false, "설치 프로그램 시작 실패: " + ex.GetBaseException().Message, LogPath);
            }
        }

        public const string DoneFileName = "update-done.flag";

        /// <summary>
        /// 재실행 감시 로그 — 사용자 폴더(다운로드 폴더)에 따로 둔다. ProgramData 의 부트스트랩 로그는 관리자 권한 프로세스가
        /// 만든 파일이라 일반 권한으로는 이어 쓰지 못할 수 있다.
        /// </summary>
        public string RelaunchLogPath => Path.Combine(DownloadDir, "update-relaunch.log");

        /// <summary>일반 권한(현재 앱과 같은 토큰)으로 재실행 감시 스크립트를 띄운다. 실패해도 설치는 진행 — 사용자가 직접 열면 된다.</summary>
        private void StartRelaunchWatcher(string exe, string donePath)
        {
            try
            {
                string watcherPath = Path.Combine(DownloadDir, "update-relaunch.ps1");
                File.WriteAllText(watcherPath, BuildRelaunchScript(), new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                var psi = new ProcessStartInfo("powershell.exe",
                    $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{watcherPath}\" " +
                    $"-Done \"{donePath}\" -Exe \"{exe}\" -Log \"{RelaunchLogPath}\"")
                {
                    UseShellExecute = false, // Verb 없음 — 상승하지 않는다
                    CreateNoWindow = true,
                };
                Process.Start(psi);
            }
            catch { /* 재실행만 빠진다 — 설치에는 영향 없음 */ }
        }

        /// <summary>
        /// 재실행 감시 스크립트 — 부트스트랩의 완료 표시를 최대 20분 기다렸다가 앱을 띄운다(일반 권한).
        /// 표시가 끝내 안 오면(부트스트랩 비정상 종료) 앱을 띄우지 않는다 — 설치 중일 수 있는 MSI 와 충돌하지 않게.
        /// </summary>
        internal static string BuildRelaunchScript() => """
            param([string]$Done, [string]$Exe, [string]$Log)
            function Write-Log([string]$m) {
                try { Add-Content -Path $Log -Value ("[{0:yyyy-MM-dd HH:mm:ss}] relaunch-watcher: {1}" -f (Get-Date), $m) -Encoding UTF8 } catch {}
            }
            $deadline = (Get-Date).AddMinutes(20)
            while (-not (Test-Path $Done) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
            if (-not (Test-Path $Done)) { Write-Log 'timeout - bootstrap did not finish, app not relaunched'; exit 1 }
            Remove-Item $Done -Force -ErrorAction SilentlyContinue
            $target = $Exe
            if (-not (Test-Path $target)) { $target = Join-Path $env:ProgramFiles 'BODA.CMS\BODA.CMS.exe' }
            if (Test-Path $target) { Write-Log ("relaunch (user token): {0}" -f $target); Start-Process -FilePath $target }
            else { Write-Log ("relaunch skipped - exe not found: {0}" -f $target) }
            """;

        /// <summary>부트스트랩 스크립트 본문 — 인자로만 동작하는 고정 내용(경로 인젝션 없음).</summary>
        internal static string BuildBootstrapScript() => """
            param([int]$AppPid, [string]$Msi, [string]$Exe, [string]$Log, [string]$CollectorMsi, [string]$Done, [switch]$DryRun)
            $ErrorActionPreference = 'Continue'
            function Write-Log([string]$m) {
                try { Add-Content -Path $Log -Value ("[{0:yyyy-MM-dd HH:mm:ss}] {1}" -f (Get-Date), $m) -Encoding UTF8 } catch {}
            }
            # /passive: 진행률만, 질문 없음. 0/3010(재부팅 권장)을 성공으로 본다.
            function Install-Msi([string]$path, [string]$msiLog) {
                $proc = Start-Process -FilePath 'msiexec.exe' -ArgumentList '/i', ('"{0}"' -f $path), '/passive', '/norestart', '/l*v', ('"{0}"' -f $msiLog) -Wait -PassThru
                return $proc.ExitCode
            }
            Write-Log ("bootstrap start: msi={0} collector={1} exe={2} pid={3} dryrun={4}" -f $Msi, $CollectorMsi, $Exe, $AppPid, $DryRun.IsPresent)

            # 1) 앱 설치가 있으면 앱 종료 대기 — msiexec files-in-use 방지 (호출 측이 종료를 시작한 상태).
            #    감시 서버만 올릴 때는 앱을 닫지 않는다.
            if ($Msi) {
                $p = Get-Process -Id $AppPid -ErrorAction SilentlyContinue
                if ($p) {
                    Write-Log ("waiting for app exit (pid={0})" -f $AppPid)
                    if (-not $p.WaitForExit(60000)) { Write-Log 'app still running after 60s - terminating'; Stop-Process -Id $AppPid -Force -ErrorAction SilentlyContinue }
                }
                Start-Sleep -Seconds 1
            }

            # 2) 모니터 앱 MSI (MajorUpgrade — 구버전 자동 제거)
            $ok = $true
            if ($Msi) {
                $code = 0
                if ($DryRun) { Write-Log 'dry-run: msiexec skipped' }
                else {
                    $msiLog = [System.IO.Path]::ChangeExtension($Log, '.msi.log')
                    $code = Install-Msi $Msi $msiLog
                    Write-Log ("msiexec exit={0} (log: {1})" -f $code, $msiLog)
                }
                $ok = ($code -eq 0 -or $code -eq 3010)
                if ($ok -and -not $DryRun) { Remove-Item $Msi -Force -ErrorAction SilentlyContinue; Write-Log 'msi removed' }
                elseif (-not $ok) { Write-Log 'install FAILED - previous version remains (MajorUpgrade rollback)' }
            }

            # 3) 같은 PC 감시 서버(Collector) MSI — 서비스 정지·교체·재시작은 MSI(ServiceControl), appsettings.json 은 보존.
            #    앱 설치 결과와 독립: 한쪽이 실패해도 다른 쪽은 진행한다.
            if ($CollectorMsi) {
                if ($DryRun) { Write-Log 'dry-run: collector msiexec skipped' }
                else {
                    $collectorLog = [System.IO.Path]::ChangeExtension($Log, '.collector.msi.log')
                    $ccode = Install-Msi $CollectorMsi $collectorLog
                    Write-Log ("collector msiexec exit={0} (log: {1})" -f $ccode, $collectorLog)
                    if ($ccode -eq 0 -or $ccode -eq 3010) { Remove-Item $CollectorMsi -Force -ErrorAction SilentlyContinue; Write-Log 'collector msi removed' }
                    else { Write-Log 'collector install FAILED - previous collector remains (MajorUpgrade rollback)'; $ok = $false }
                }
            }

            # 4) 완료 표시 — 앱 재실행은 앱이 띄워 둔 일반 권한 감시 프로세스가 한다(여기서 띄우면 관리자 권한이 넘어간다).
            if ($Done) {
                try { Set-Content -Path $Done -Value ("ok={0}" -f $ok) -Encoding UTF8; Write-Log 'done flag written' }
                catch { Write-Log ("done flag FAILED: {0}" -f $_.Exception.Message) }
            }
            Write-Log ("bootstrap end: ok={0}" -f $ok)
            """;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_ownsHttp) _http.Dispose();
        }
    }
}

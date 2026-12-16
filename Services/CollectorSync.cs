using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;

namespace BODA.CMS.Services
{
    /// <summary>
    /// 감시 서버(Collector) 로봇 구성 동기화 — 앱에서 고른 제조사/IP가 웹 대시보드에도 반영되게
    /// PUT /api/robots 를 호출한다. 감시 서버가 없거나 꺼져 있으면 조용히 생략(최선 노력).
    ///
    /// 대상 주소: 기본 http://localhost:5100 (감시 서버와 같은 PC).
    /// 감시 서버가 다른 PC면 환경 변수 BODA_COLLECTOR_URL 로 지정 (예: http://192.168.1.50:5100).
    /// </summary>
    /// <summary>감시 서버 버전 조회 결과. Reachable && Version==null = /api/version 이 없는 구버전(v0.7.10 이하).</summary>
    public sealed record CollectorVersionProbe(bool Reachable, Version? Version)
    {
        public static readonly CollectorVersionProbe Unreachable = new(false, null);
        public bool IsLegacy => Reachable && Version is null;

        /// <summary>
        /// 앱 버전과 비교한 경고 문구 — 같거나 확인할 수 없으면 빈 문자열.
        /// olderHint = 감시 서버가 뒤처졌을 때 덧붙일 "어떻게 올리는지" 안내.
        /// </summary>
        public string DescribeGap(Version app, string olderHint)
        {
            if (!Reachable) return string.Empty;
            Version a = LocalCollector.Normalize(app);
            if (Version is null)
                return $"감시 서버가 v0.7.10 이하 구버전입니다 (모니터 앱 v{a}) — 이상 판정 규칙이 달라 업데이트가 필요합니다. {olderHint}".TrimEnd();
            Version c = LocalCollector.Normalize(Version);
            if (c < a)
                return $"감시 서버 v{c} 가 모니터 앱 v{a} 보다 오래되었습니다 — 이상 판정 규칙이 다를 수 있어 업데이트가 필요합니다. {olderHint}".TrimEnd();
            if (c > a)
                return $"감시 서버 v{c} 가 모니터 앱 v{a} 보다 새 버전입니다 — 헤더의 업데이트 버튼으로 앱을 올리세요.";
            return string.Empty;
        }

        /// <summary>
        /// 이 PC 에 감시 서버 서비스가 설치돼 있는데 응답이 없을 때의 경고 — 미접속을 "감시 서버 없음"과 구분한다.
        /// 다른 PC 의 감시 서버이거나 이 PC 에 서비스가 없으면 빈 문자열(앱 단독 사용도 정상).
        /// </summary>
        public static (string Badge, string Warning) Unresponsive(bool localServiceInstalled, bool isLocal) =>
            localServiceInstalled && isLocal
                ? ("⚠ 감시 서버 응답 없음",
                   "이 PC에 감시 서버 서비스가 설치되어 있지만 응답하지 않습니다 (부팅 직후 1~2분은 정상). " +
                   "계속되면 관리자 PowerShell에서 sc.exe start BODA.CMS.Collector 를 실행하거나 PC를 다시 시작하세요.")
                : (string.Empty, string.Empty);

        /// <summary>헤더용 짧은 문구 — 차이가 없거나 확인 불가면 빈 문자열.</summary>
        public string ShortGap(Version app)
        {
            if (!Reachable) return string.Empty;
            if (Version is null) return "⚠ 감시 서버 구버전 — 업데이트 필요";
            Version c = LocalCollector.Normalize(Version), a = LocalCollector.Normalize(app);
            return c < a ? $"⚠ 감시 서버 v{c} — 업데이트 필요"
                : c > a ? $"⚠ 앱 업데이트 필요 (감시 서버 v{c})"
                : string.Empty;
        }
    }

    public sealed class CollectorSync
    {
        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };
        private readonly string _baseUrl =
            Environment.GetEnvironmentVariable("BODA_COLLECTOR_URL")?.TrimEnd('/') ?? "http://localhost:5100";

        /// <summary>감시 서버(웹 대시보드) 기본 주소 — 앱에서 브라우저로 열 때도 같은 규칙을 쓴다.</summary>
        public string BaseUrl => _baseUrl;

        /// <summary>감시 서버가 같은 PC(localhost)인가 — 업데이트 안내 문구가 달라진다.</summary>
        public bool IsLocal =>
            Uri.TryCreate(_baseUrl, UriKind.Absolute, out Uri? uri) && (uri.IsLoopback
                || string.Equals(uri.Host, Environment.MachineName, StringComparison.OrdinalIgnoreCase));

        private sealed record RobotDto(string RobotId, string Vendor, string Host);
        private sealed record VersionDto(string? Version);

        /// <summary>
        /// 감시 서버 버전 조회 (GET /api/version). 미접속이면 Reachable=false.
        /// 응답은 오는데 404 면 이 API 가 생기기 전(v0.7.10 이하) 감시 서버 — Reachable=true, Version=null.
        /// </summary>
        public async Task<CollectorVersionProbe> GetVersionAsync()
        {
            try
            {
                using HttpResponseMessage r = await _http.GetAsync($"{_baseUrl}/api/version");
                if (r.StatusCode == System.Net.HttpStatusCode.NotFound) return new CollectorVersionProbe(true, null);
                if (!r.IsSuccessStatusCode) return CollectorVersionProbe.Unreachable;
                VersionDto? dto = await r.Content.ReadFromJsonAsync<VersionDto>();
                return Version.TryParse(dto?.Version, out Version? v)
                    ? new CollectorVersionProbe(true, v)
                    : CollectorVersionProbe.Unreachable;
            }
            catch
            {
                return CollectorVersionProbe.Unreachable;
            }
        }

        /// <summary>동기화 시도 — 결과를 사람이 읽을 로그 문장으로 돌려준다 (실패해도 예외 없음).</summary>
        public async Task<string> TrySyncAsync(string vendorId, string host)
        {
            try
            {
                // 여러 대를 감시 중인 서버는 건드리지 않는다 — 이 앱은 로봇 1대 진단 화면이라
                // 전체 목록을 덮으면 현장 구성이 날아간다.
                List<RobotDto> current;
                using (HttpResponseMessage get = await _http.GetAsync($"{_baseUrl}/api/robots"))
                {
                    if (!get.IsSuccessStatusCode)
                        return $"감시 서버 동기화 생략 — 응답 {(int)get.StatusCode} ({_baseUrl})";
                    current = await get.Content.ReadFromJsonAsync<List<RobotDto>>() ?? new List<RobotDto>();
                }
                if (current.Count > 1)
                    return "감시 서버가 여러 로봇을 감시 중 — 자동 반영을 생략합니다 (appsettings.json 으로 관리하세요).";

                // 같은 벤더면 현장에서 지어준 이름(RobotId)을 보존, 벤더가 바뀌면 새 기본 이름.
                string robotId = current.Count == 1 && string.Equals(current[0].Vendor, vendorId, StringComparison.OrdinalIgnoreCase)
                    ? current[0].RobotId
                    : $"{vendorId}-01";

                var payload = new[] { new RobotDto(robotId, vendorId, host) };
                using HttpResponseMessage put = await _http.PutAsJsonAsync($"{_baseUrl}/api/robots", payload);
                return put.IsSuccessStatusCode
                    ? $"감시 서버(대시보드)에 반영됨: {vendorId} @ {host}"
                    : $"감시 서버 반영 실패 — 응답 {(int)put.StatusCode}";
            }
            catch (Exception ex)
            {
                return $"감시 서버 미접속 — 동기화 생략 (이 PC에 감시 서버가 없으면 정상): {ex.GetBaseException().Message}";
            }
        }
    }
}

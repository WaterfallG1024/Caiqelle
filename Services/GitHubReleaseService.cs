using System;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace Caiqelle.Services
{
    public class ReleaseInfo
    {
        [JsonPropertyName("tag_name")]
        public string TagName { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("body")]
        public string Body { get; set; } = string.Empty;

        [JsonPropertyName("html_url")]
        public string HtmlUrl { get; set; } = string.Empty;

        [JsonPropertyName("published_at")]
        public DateTime? PublishedAt { get; set; }
    }

    public class GitHubReleaseService
    {
        private static readonly HttpClient _httpClient = CreateHttpClient();
        private const string RepoOwner = "WaterfallG1024";
        private const string RepoName = "Caiqelle";
        private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);

        private ReleaseInfo? _cachedRelease;
        private string? _cachedETag;
        private DateTime _lastFetchedUtc = DateTime.MinValue;

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(10),
                MaxResponseContentBufferSize = 1024 * 1024 // 1MB 上限
            };
            client.DefaultRequestHeaders.Add("User-Agent", "Caiqelle-App");
            return client;
        }

        public async Task<ReleaseInfo?> GetLatestReleaseAsync()
        {
            if (_cachedRelease != null && (DateTime.UtcNow - _lastFetchedUtc) < CacheDuration)
            {
                return _cachedRelease;
            }

            try
            {
                string url = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrWhiteSpace(_cachedETag))
                {
                    request.Headers.TryAddWithoutValidation("If-None-Match", _cachedETag);
                }

                using var response = await _httpClient.SendAsync(request);
                _lastFetchedUtc = DateTime.UtcNow;

                if (response.StatusCode == System.Net.HttpStatusCode.NotModified && _cachedRelease != null)
                {
                    return _cachedRelease;
                }
                if (!response.IsSuccessStatusCode)
                {
                    return _cachedRelease;
                }

                string json = await response.Content.ReadAsStringAsync();
                var release = JsonSerializer.Deserialize<ReleaseInfo>(json);
                if (release != null && !string.IsNullOrWhiteSpace(release.HtmlUrl))
                {
                    string expectedPrefix = $"https://github.com/{RepoOwner}/{RepoName}/";
                    if (!Uri.TryCreate(release.HtmlUrl, UriKind.Absolute, out var parsedUri) ||
                        !string.Equals(parsedUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                        !parsedUri.AbsoluteUri.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        release.HtmlUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases";
                    }
                }
                if (release != null)
                {
                    _cachedRelease = release;
                    _cachedETag = response.Headers.ETag?.Tag;
                }
                return release;
            }
            catch
            {
                // オフラインや接続タイムアウト時は静かにキャッシュまたは null を返却
                return _cachedRelease;
            }
        }
    }
}

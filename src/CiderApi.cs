using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DiffuseWindows
{
    /// <summary>
    /// Client for Cider's local REST API (https://taproom.cider.sh/docs/api), served on
    /// 127.0.0.1:10767. Every call needs an <c>apptoken</c> header; the token is obtained once
    /// through Cider's consent dialog (POST /api/v2/auth/request) and kept in
    /// %APPDATA%\DiffuseWindows\cider-token.txt.
    /// </summary>
    internal sealed class CiderApi : IDisposable
    {
        public const string BaseUrl = "http://127.0.0.1:10767";
        private static readonly string[] RequestedScopes = { "lyrics", "playback" };
        private static readonly TimeSpan AuthTimeout = TimeSpan.FromSeconds(130); // Cider waits up to 2 min for the user

        private readonly HttpClient _http;
        private readonly object _tokenLock = new object();
        private readonly SemaphoreSlim _authGate = new SemaphoreSlim(1, 1);
        private string _token;
        private bool _tokenLoaded;
        private bool _authAttempted;

        public CiderApi()
        {
            _http = new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        }

        public void Dispose()
        {
            _http.Dispose();
            _authGate.Dispose();
        }

        public struct Response
        {
            public int Status; // 0 = Cider not reachable or timed out
            public string Body;
            public string ErrorCode;
            public bool Ok { get { return Status >= 200 && Status < 300 && Body != null; } }
        }

        private static string TokenFilePath
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "DiffuseWindows", "cider-token.txt");
            }
        }

        public bool HasToken { get { return !string.IsNullOrEmpty(Token); } }

        private string Token
        {
            get
            {
                lock (_tokenLock)
                {
                    if (!_tokenLoaded)
                    {
                        _tokenLoaded = true;
                        try
                        {
                            if (File.Exists(TokenFilePath)) _token = File.ReadAllText(TokenFilePath).Trim();
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Info("Cider token could not be read: " + ex.Message);
                        }
                    }
                    return _token;
                }
            }
        }

        private void StoreToken(string token)
        {
            lock (_tokenLock)
            {
                _token = string.IsNullOrEmpty(token) ? null : token;
                _tokenLoaded = true;
                try
                {
                    if (_token == null)
                    {
                        if (File.Exists(TokenFilePath)) File.Delete(TokenFilePath);
                    }
                    else
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(TokenFilePath));
                        File.WriteAllText(TokenFilePath, _token);
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Info("Cider token could not be saved: " + ex.Message);
                }
            }
        }

        /// <summary>Lets the next <see cref="EnsureTokenAsync"/> show Cider's consent dialog again.</summary>
        public void AllowAuthRetry()
        {
            _authAttempted = false;
        }

        /// <summary>
        /// Returns true when a token is available. Without one, asks Cider for a token once per
        /// session (or after <see cref="AllowAuthRetry"/>): Cider shows a consent dialog and the call
        /// waits until the user answers. <paramref name="onPrompt"/> runs just before the request.
        /// </summary>
        public async Task<bool> EnsureTokenAsync(Action onPrompt, CancellationToken ct)
        {
            if (HasToken) return true;
            if (_authAttempted) return false;
            await _authGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (HasToken) return true;
                if (_authAttempted) return false;
                _authAttempted = true;
                if (onPrompt != null) onPrompt();

                string body = "{\"app_name\":\"Diffuse\",\"scopes\":[\"" + string.Join("\",\"", RequestedScopes) + "\"]}";
                Response resp = await SendAsync(HttpMethod.Post, "/api/v2/auth/request", body, false, AuthTimeout, ct).ConfigureAwait(false);
                if (!resp.Ok)
                {
                    AppLogger.Info("Cider auth request failed: " + Describe(resp));
                    // Cider not running, or it closed the socket (it does after 30 s) while the dialog
                    // was still open: ask again on the next track. A denial is final for this session.
                    if (resp.Status == 0 || resp.ErrorCode == "AUTH_REQUEST_BUSY") _authAttempted = false;
                    return false;
                }
                using (JsonDocument doc = JsonDocument.Parse(resp.Body))
                {
                    JsonElement data, tokenEl;
                    if (doc.RootElement.TryGetProperty("data", out data) &&
                        data.TryGetProperty("token", out tokenEl) && tokenEl.ValueKind == JsonValueKind.String)
                    {
                        StoreToken(tokenEl.GetString());
                        AppLogger.Info("Cider API token granted");
                        return HasToken;
                    }
                }
                AppLogger.Info("Cider auth response had no token");
                return false;
            }
            finally
            {
                _authGate.Release();
            }
        }

        /// <summary>GET with the stored token. A rejected token is forgotten so the next lookup asks again.</summary>
        public async Task<Response> GetAsync(string pathAndQuery, TimeSpan timeout, CancellationToken ct)
        {
            Response resp = await SendAsync(HttpMethod.Get, pathAndQuery, null, true, timeout, ct).ConfigureAwait(false);
            if (resp.Status == 403 && resp.ErrorCode == "UNAUTHORIZED_APP_TOKEN")
            {
                AppLogger.Info("Cider rejected the stored API token; it was revoked or Cider was reset");
                StoreToken(null);
                AllowAuthRetry();
            }
            return resp;
        }

        public static string Describe(Response resp)
        {
            if (resp.Status == 0) return "Cider not reachable";
            return "HTTP " + resp.Status + (string.IsNullOrEmpty(resp.ErrorCode) ? "" : " " + resp.ErrorCode);
        }

        private async Task<Response> SendAsync(HttpMethod method, string pathAndQuery, string jsonBody, bool withToken, TimeSpan timeout, CancellationToken ct)
        {
            using (var req = new HttpRequestMessage(method, BaseUrl + pathAndQuery))
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                if (withToken)
                {
                    string token = Token;
                    if (!string.IsNullOrEmpty(token)) req.Headers.TryAddWithoutValidation("apptoken", token);
                }
                if (jsonBody != null) req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                timeoutCts.CancelAfter(timeout);
                try
                {
                    using (HttpResponseMessage resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false))
                    {
                        byte[] bytes = await resp.Content.ReadAsByteArrayAsync(timeoutCts.Token).ConfigureAwait(false);
                        string body = Encoding.UTF8.GetString(bytes);
                        var result = new Response { Status = (int)resp.StatusCode, Body = body };
                        if (result.Status >= 400) result.ErrorCode = ReadErrorCode(body);
                        return result;
                    }
                }
                catch (OperationCanceledException)
                {
                    if (ct.IsCancellationRequested) throw;
                    return new Response();
                }
                catch (HttpRequestException)
                {
                    return new Response();
                }
            }
        }

        /// <summary>Reads <c>{"error":{"code":…}}</c> or the legacy flat <c>{"error":"CODE"}</c>.</summary>
        private static string ReadErrorCode(string body)
        {
            if (string.IsNullOrEmpty(body) || !body.TrimStart().StartsWith("{", StringComparison.Ordinal)) return null;
            try
            {
                using (JsonDocument doc = JsonDocument.Parse(body))
                {
                    JsonElement error, code;
                    if (!doc.RootElement.TryGetProperty("error", out error)) return null;
                    if (error.ValueKind == JsonValueKind.String) return error.GetString();
                    if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out code) &&
                        code.ValueKind == JsonValueKind.String) return code.GetString();
                }
            }
            catch (JsonException)
            {
            }
            return null;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Mail;
using System.Text.RegularExpressions;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace LevinOCR
{
    internal enum Service { MyMemory, MyMemoryEmail, Google, DeepSeek }

    internal sealed class Translator
    {
        static HttpClient CreateClient(int timeout) => new HttpClient(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            AllowAutoRedirect = false,
            UseCookies = false
        }) { Timeout = TimeSpan.FromSeconds(timeout), MaxResponseContentBufferSize = 2 * 1024 * 1024 };

        static readonly HttpClient http = CreateClient(9);
        static readonly HttpClient deepSeekHttp = CreateClient(30);
        readonly DeepSeekApi deepSeek;

        readonly HttpClient client;
        readonly string endpoint;
        readonly Service service;
        readonly bool english;
        readonly SemaphoreSlim gate = new(1,1);
        DateTime nextRequest;
        DateTime quotaUntil;
        readonly Dictionary<string, string> cache = new();
        readonly Queue<string> order = new();

        public Translator(string source, string target, HttpClient client = null,
                          Service service = Service.MyMemory, string email = "", string apiKey = "")
        {
            this.client = client ?? (service == Service.DeepSeek ? deepSeekHttp : http);
            this.service = service;
            english = source == "en";
            if (service == Service.DeepSeek)
            {
                deepSeek = new DeepSeekApi(this.client, source, target, apiKey);
                return;
            }
            if (service == Service.Google)
            {
                endpoint = "https://translate.googleapis.com/translate_a/single?client=gtx&dt=t&sl=" +
                    Uri.EscapeDataString(source) + "&tl=" + Uri.EscapeDataString(target);
                return;
            }
            endpoint = "https://api.mymemory.translated.net/get?langpair=" +
                Uri.EscapeDataString(source + "|" + target);
            if (service == Service.MyMemoryEmail)
            {
                if (!ValidEmail(email)) throw new ArgumentException("请填写有效邮箱，或选择其他翻译服务。");
                endpoint += "&de=" + Uri.EscapeDataString(email);
            }
        }

        internal static bool ValidEmail(string email)
        {
            if (string.IsNullOrWhiteSpace(email) || email.Length > 254) return false;
            try {
                var address = new MailAddress(email);
                return address.Address == email && address.Host.Contains(".") && !address.Host.EndsWith(".");
            } catch (FormatException) { return false; }
        }

        // Split on natural boundaries, in UTF-8 bytes rather than UTF-16 characters.
        internal static IEnumerable<string> Split(string text, int byteLimit = 500)
        {
            if (byteLimit < 4) throw new ArgumentOutOfRangeException(nameof(byteLimit));
            int start = 0, cut = 0, bytes = 0;
            for (int i = 0; i < text.Length;)
            {
                int count = char.IsSurrogatePair(text, i) ? 2 : 1;
                int size = count == 2 ? 4 : text[i] < 128 ? 1 : text[i] < 2048 ? 2 : 3;
                if (bytes + size > byteLimit)
                {
                    int end = cut > start ? cut : i;
                    yield return text.Substring(start, end - start);
                    i = start = end;
                    bytes = 0;
                    continue;
                }
                bytes += size;
                if (char.IsWhiteSpace(text[i]) || "。！？.!?，,".IndexOf(text[i]) >= 0)
                    cut = i + count;
                i += count;
            }
            if (start < text.Length) yield return text.Substring(start);
        }

        public async Task<string> TranslateAsync(string text, CancellationToken ct)
        {
            // A paused request may still be winding down when the user resumes.
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try {
                if (english) text = JoinWrappedLines(text);
                return await TranslateCore(text, ct).ConfigureAwait(false);
            }
            catch (QuotaException) {
                if (DateTime.UtcNow >= quotaUntil) quotaUntil = DateTime.UtcNow.AddMinutes(10);
                throw;
            }
            catch (RateLimitException ex) { nextRequest = DateTime.UtcNow.AddSeconds(ex.Seconds); throw; }
            finally { gate.Release(); }
        }

        // Keep the OCR text intact for the floating window. Join only soft English
        // line breaks for translation, e.g. "located\non the outskirts".
        internal static string JoinWrappedLines(string text) =>
            Regex.Replace(text, @"(?<=[a-zA-Z,])[ \t]*\r?\n[ \t]*(?=[a-z]|(?:On|In|At|From|To|Of|For|With|And|Or|By)\b)", " ");

        async Task<string> TranslateCore(string text, CancellationToken ct)
        {
            var output = new StringBuilder();
            foreach (string segment in Split(text, deepSeek == null ? 500 : 4096))
            {
                ct.ThrowIfCancellationRequested();
                string key = segment.Trim();
                if (key.Length == 0) { output.Append(segment); continue; }
                if (!cache.TryGetValue(key, out string answer))
                {
                    if (DateTime.UtcNow < quotaUntil) throw new QuotaException();
                    if (DateTime.UtcNow < nextRequest)
                        throw new RateLimitException(nextRequest - DateTime.UtcNow);
                    answer = deepSeek != null
                        ? await deepSeek.TranslateAsync(key, ct).ConfigureAwait(false)
                        : await GetTranslationAsync(key, ct).ConfigureAwait(false);
                    if (cache.Count >= 100) cache.Remove(order.Dequeue());
                    order.Enqueue(key);
                    cache.Add(key, answer);
                }
                if (output.Length > 0 && char.IsWhiteSpace(segment[0])) output.Append(' ');
                output.Append(answer);
                if (char.IsWhiteSpace(segment[segment.Length - 1]))
                    output.Append(segment.EndsWith("\n") ? '\n' : ' ');
            }
            return output.ToString().Trim();
        }

        async Task<string> GetTranslationAsync(string text, CancellationToken ct)
        {
            string url = endpoint + "&q=" + Uri.EscapeDataString(text);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("LevinOCR/" + typeof(Translator).Assembly.GetName().Version.ToString(2));
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
            if ((int)response.StatusCode == 429)
            {
                var delay = response.Headers.RetryAfter;
                string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (service != Service.Google && IsQuota(body)) throw new QuotaException();
                throw new RateLimitException(delay?.Delta ?? (delay?.Date - DateTimeOffset.UtcNow));
            }
            response.EnsureSuccessStatusCode();
            string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            return service == Service.Google ? ParseGoogle(json) : Parse(json);
        }

        static string ParseGoogle(string json)
        {
            var root = new JavaScriptSerializer().DeserializeObject(json) as object[];
            if (root == null || root.Length == 0 || root[0] is not object[] parts)
                throw new FormatException();
            var output = new StringBuilder();
            foreach (var item in parts)
                if (item is object[] row && row.Length > 0 && row[0] is string value)
                    output.Append(value);
            string answer = output.ToString().Trim();
            if (answer.Length == 0) throw new FormatException();
            return answer;
        }

        static bool IsQuota(string body) =>
            Regex.IsMatch(body ?? "", @"""quotaFinished""\s*:\s*""?true\b|used all available free translations|daily (?:limit|quota) (?:exceeded|reached)",
                          RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static string Parse(string json)
        {
            var root = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
            if (root == null) throw new FormatException();
            root.TryGetValue("responseStatus", out object status);
            if (root.TryGetValue("quotaFinished", out var flag) && string.Equals(
                    Convert.ToString(flag), "true", StringComparison.OrdinalIgnoreCase)) throw new QuotaException();
            if (Convert.ToString(status, CultureInfo.InvariantCulture) == "429")
            {
                if (IsQuota(json)) throw new QuotaException();
                throw new RateLimitException();
            }
            if (Convert.ToString(status, CultureInfo.InvariantCulture) != "200" ||
                !root.TryGetValue("responseData", out var data) ||
                data is not Dictionary<string, object> item ||
                !item.TryGetValue("translatedText", out var value) ||
                value is not string translated || string.IsNullOrWhiteSpace(translated))
                throw new FormatException();
            return WebUtility.HtmlDecode(translated).Trim();
        }
    }

    internal sealed class QuotaException : Exception { }
    internal sealed class RateLimitException : Exception
    {
        public int Seconds { get; }
        public RateLimitException(TimeSpan? delay = null) =>
            Seconds = (int)Math.Min(int.MaxValue, Math.Max(1, Math.Ceiling(delay?.TotalSeconds ?? 60)));
    }
}

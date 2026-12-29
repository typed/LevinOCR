using System;
using System.Diagnostics;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace LevinOCR
{
    internal enum Phase { Reading, Waiting, Translating, Ready, Error }

    // All state transitions run on the UI context. One OCR job and at most one
    // translation can be active. A late network reply never replaces newer text.
    internal sealed class LiveSession
    {
        readonly Func<CancellationToken, Task<string>> read;
        readonly Func<string, CancellationToken, Task<string>> translate;
        readonly Func<bool> overlaps;
        readonly Action<Phase, string, string> show;
        readonly int interval;
        readonly SemaphoreSlim manual;
        readonly CancellationTokenSource stop = new();
        string latest;
        int blankFrames;
        int generation;
        bool requestPending, answered, halted, finished;
        DateTime retry;
        string retryReason;
        Task request = Task.CompletedTask;

        public LiveSession(Func<CancellationToken, Task<string>> read,
            Func<string, CancellationToken, Task<string>> translate,
            Func<bool> overlaps, Action<Phase, string, string> show, int? interval = 750)
        {
            this.read = read;
            this.translate = translate;
            this.overlaps = overlaps;
            this.show = show;
            this.interval = interval.GetValueOrDefault();
            if (!interval.HasValue) manual = new SemaphoreSlim(0, 1);
        }

        public void Stop() { if (!finished && !stop.IsCancellationRequested) stop.Cancel(); }

        public void Trigger()
        {
            if (manual == null || finished || stop.IsCancellationRequested || manual.CurrentCount != 0) return;
            generation++;
            manual.Release();
        }

        public async Task RunAsync()
        {
            var ct = stop.Token;
            if (manual == null) show(Phase.Reading, "正在识别选区…", "");
            else show(Phase.Waiting, "按空格键翻译一次", "");
            try
            {
                while (!ct.IsCancellationRequested && !halted)
                {
                    if (manual != null)
                    {
                        await manual.WaitAsync(ct);
                        ct.ThrowIfCancellationRequested();
                        show(Phase.Reading, "正在识别选区…", "");
                    }
                    int capture = generation;
                    var clock = Stopwatch.StartNew();
                    if (overlaps()) Blocked("请将浮窗移出选区");
                    else
                    {
                        try {
                            string text = await Task.Run(() => read(ct), ct);
                            ct.ThrowIfCancellationRequested();
                            if (halted) break;
                            if (overlaps()) Blocked("请将浮窗移出选区");
                            else if (manual == null) Observe(text.Trim(), ct);
                            else if (capture == generation) request = SubmitOnce(text.Trim(), capture, ct, request);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                        catch (Exception) when (!ct.IsCancellationRequested)
                        {
                            Blocked("无法读取选区，请重新框选");
                        }
                    }
                    if (manual != null) continue;
                    // A confirmation read is also a screenshot. Respect the chosen
                    // polling interval, even while the original text is changing.
                    await Task.Delay(Math.Max(30, interval - (int)clock.ElapsedMilliseconds), ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception) when (ct.IsCancellationRequested) { }
            finally { await request; finished = true; manual?.Dispose(); stop.Dispose(); }
        }

        async Task SubmitOnce(string text, int capture, CancellationToken ct, Task previous)
        {
            latest = text;
            if (text.Length == 0) show(Phase.Waiting, "未识别到文字，按空格重试", "");
            else show(Phase.Translating, "正在翻译…", text);
            // Keep the frame captured on the key press, even if an earlier
            // translation is still running. Only the latest frame can publish.
            await previous;
            if (text.Length == 0 || capture != generation || ct.IsCancellationRequested) return;
            if (DateTime.UtcNow < retry) show(Phase.Error, retryReason, text);
            else await TranslateAsync(text, capture, ct);
        }

        void Blocked(string reason)
        {
            generation++;
            latest = null;
            blankFrames = 0;
            if (!halted) show(Phase.Error, reason, "");
        }

        void Observe(string text, CancellationToken ct)
        {
            if (text.Length == 0)
            {
                if (++blankFrames < 2 || latest == "") return;
                latest = "";
                generation++;
                show(Phase.Waiting, "等待选区中出现文字…", "");
                return;
            }
            bool interrupted = blankFrames > 0;
            blankFrames = 0;
            if (text != latest)
            {
                latest = text;
                answered = false;
                generation++;
                if (DateTime.UtcNow < retry) show(Phase.Error, retryReason, text);
                else show(Phase.Reading, interval >= 1000 ?
                    $"等待复查 · {interval / 1000.0:0.###} 秒" : "正在识别对白…", text);
                return;
            }
            if (interrupted && !answered) return;
            if (!answered && !requestPending && DateTime.UtcNow >= retry)
            {
                show(Phase.Translating, "正在翻译…", text);
                request = TranslateAsync(text, generation, ct);
            }
        }

        async Task TranslateAsync(string text, int id, CancellationToken ct)
        {
            requestPending = true;
            try {
                string result = await Task.Run(() => translate(text, ct), ct);
                if (!ct.IsCancellationRequested && id == generation)
                {
                    answered = true;
                    show(Phase.Ready, result, text);
                }
            }
            catch (Exception e)
            {
                if (ct.IsCancellationRequested) return;
                if (e is DeepSeekError problem)
                {
                    // Don't resend a potentially billable request on a timer.
                    halted = problem.AccountError;
                    if (halted || id == generation) {
                        answered = true;
                        show(Phase.Error, problem.Message, latest ?? "");
                    }
                    if (halted) Stop();
                    return;
                }
                if (e is QuotaException)
                {
                    if (id == generation) {
                        answered = true;
                        show(Phase.Error, "MyMemory 额度已用完，请返回主窗口切换服务", text);
                    }
                    return;
                }
                var limit = e as RateLimitException;
                retry = DateTime.UtcNow.AddSeconds(limit?.Seconds ?? 8);
                retryReason = limit != null ? "服务暂时限流，稍后自动重试或返回切换服务" :
                    e is HttpRequestException || e is OperationCanceledException
                    ? "无法连接翻译服务，8 秒后重试" : "翻译服务返回异常，8 秒后重试";
                if (manual != null) retryReason = limit != null ? "服务暂时限流，稍后按空格重试或返回切换服务" :
                    "翻译失败，请在 8 秒后按空格重试";
                if (latest?.Length > 0 && (manual == null || id == generation)) show(Phase.Error, retryReason, latest);
            }
            finally { requestPending = false; }
        }
    }
}

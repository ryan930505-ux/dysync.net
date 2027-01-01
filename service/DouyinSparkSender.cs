using System.Text;
using System.Text.RegularExpressions;
using dy.net.extension;
using dy.net.utils;
using Newtonsoft.Json.Linq;
using Serilog;

namespace dy.net.service
{
    public sealed class SparkSendItem
    {
        public string TargetId { get; set; }
        public string FriendName { get; set; }
        public string AlternateName { get; set; }
        public string SecUid { get; set; }
        public string Uid { get; set; }
        public string Message { get; set; }
    }

    public sealed class SparkSendOutcome
    {
        public SparkSendItem Item { get; set; }
        public bool Success { get; set; }
        /// <summary>今天已经聊过，按要求跳过发送，不算失败。</summary>
        public bool Skipped { get; set; }
        public string Error { get; set; }
    }

    /// <summary>
    /// 通过内置无头浏览器打开抖音创作者聊天页，按昵称在会话列表中定位好友并发送一条消息。
    /// 整个流程串行执行，避免多账号并发触发风控；每次发送前校验输入框为空，发送后以输入框清空作为送达依据。
    /// </summary>
    [ServiceLifetime(Microsoft.Extensions.DependencyInjection.ServiceLifetime.Singleton)]
    public class DouyinSparkSender
    {
        public const string DefaultChatUrl = "https://www.douyin.com/chat?isPopup=1";
        public const string DefaultCreatorChatUrl = "https://creator.douyin.com/creator-micro/data/following/chat";
        private const int ViewportWidth = 1280;
        private const int ViewportHeight = 900;
        private static readonly SemaphoreSlim RunGate = new(1, 1);

        private sealed class BrowserSession : IAsyncDisposable
        {
            public CdpClient Cdp { get; set; }
            public string TargetId { get; set; }
            public string PageSessionId { get; set; }
            public string BrowserContextId { get; set; }
            public async ValueTask DisposeAsync()
            {
                if (Cdp == null) return;
                if (!string.IsNullOrEmpty(BrowserContextId))
                {
                    try { await Cdp.SendAsync("Target.disposeBrowserContext", new { browserContextId = BrowserContextId }, timeoutMs: 3000); } catch { }
                }
                try { await Cdp.DisposeAsync(); } catch { }
            }
        }

        public async Task<List<SparkSendOutcome>> SendAsync(
            string cookieHeader,
            IReadOnlyList<SparkSendItem> items,
            CancellationToken cancellationToken = default)
        {
            var outcomes = new List<SparkSendOutcome>();
            if (items == null || items.Count == 0) return outcomes;
            if (string.IsNullOrWhiteSpace(cookieHeader))
            {
                foreach (var item in items)
                    outcomes.Add(new SparkSendOutcome { Item = item, Success = false, Error = "当前抖音账号没有 Cookie，请先到抖音授权页扫码登录" });
                return outcomes;
            }
            // 抖音网页登录态核心 Cookie；没有它说明账号未登录或授权不完整
            if (!Regex.IsMatch(cookieHeader, @"(^|;\s*)sessionid(_ss)?=", RegexOptions.IgnoreCase))
            {
                foreach (var item in items)
                    outcomes.Add(new SparkSendOutcome { Item = item, Success = false, Error = "当前账号 Cookie 缺少抖音登录凭证 sessionid，请先到抖音授权页重新扫码登录" });
                return outcomes;
            }

            await RunGate.WaitAsync(cancellationToken);
            QrBrowserHandle browser = null;
            BrowserSession session = null;
            try
            {
                browser = await QrBrowserProvider.AcquireAsync(cancellationToken);
                session = await OpenChatSessionAsync(browser.WebSocketUrl, cookieHeader, cancellationToken);
                var pending = new Dictionary<string, SparkSendItem>(StringComparer.Ordinal);
                foreach (var item in items)
                {
                    var key = NormalizeName(item.FriendName);
                    if (string.IsNullOrEmpty(key))
                    {
                        outcomes.Add(new SparkSendOutcome { Item = item, Success = false, Error = "好友昵称为空" });
                        continue;
                    }
                    if (pending.ContainsKey(key))
                    {
                        outcomes.Add(new SparkSendOutcome { Item = item, Success = false, Error = "存在重复的好友昵称，请勿重复添加" });
                        continue;
                    }
                    pending[key] = item;
                }

                await ScanAndSendAsync(session, pending, outcomes, cancellationToken);

                // 会话列表可能只渲染最近聊过的人（虚拟列表/未聊过），剩余好友用聊天页搜索框逐个查找
                foreach (var item in pending.Values.ToList())
                {
                    var search = await SearchAndSendAsync(session, item, cancellationToken);
                    if (search.Handled) pending.Remove(NormalizeName(item.FriendName));
                    outcomes.Add(new SparkSendOutcome
                    {
                        Item = item,
                        Success = search.Success,
                        Skipped = search.Skipped,
                        Error = search.Success || search.Skipped ? null : (search.Error ?? "未在聊天列表或搜索结果中找到该好友（需要互相关注或可私信，请核对昵称或备注名）")
                    });
                    await Task.Delay(1200, cancellationToken);
                }

                // 聊天搜索找不到时（备注名不同、聊天搜索不覆盖等），用互关列表里的 sec_uid 打开主页点「私信」兜底。
                foreach (var outcome in outcomes.Where(o => !o.Success && !o.Skipped && !string.IsNullOrWhiteSpace(o.Item.SecUid)).ToList())
                {
                    var profile = await SendViaProfileAsync(session, outcome.Item, cancellationToken);
                    if (profile.Ok)
                    {
                        outcome.Success = true;
                        outcome.Skipped = false;
                        outcome.Error = null;
                        pending.Remove(NormalizeName(outcome.Item.FriendName));
                    }
                    else if (profile.Skipped)
                    {
                        outcome.Skipped = true;
                        outcome.Error = null;
                        pending.Remove(NormalizeName(outcome.Item.FriendName));
                    }
                    else if (!string.IsNullOrWhiteSpace(profile.Error))
                    {
                        outcome.Error = profile.Error;
                    }
                }
                return outcomes;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "自动续火花浏览器发送失败");
                var msg = ex is InvalidOperationException ? ex.Message : "浏览器自动化发送失败：" + ex.Message;
                foreach (var item in items)
                {
                    if (!outcomes.Any(o => o.Item.TargetId == item.TargetId))
                        outcomes.Add(new SparkSendOutcome { Item = item, Success = false, Error = msg });
                }
                return outcomes;
            }
            finally
            {
                if (session != null) await session.DisposeAsync();
                if (browser != null) await browser.DisposeAsync();
                RunGate.Release();
            }
        }

        private async Task<BrowserSession> OpenChatSessionAsync(string webSocketUrl, string cookieHeader, CancellationToken ct)
        {
            var cdp = await CdpClient.ConnectAsync(webSocketUrl, ct);
            var session = new BrowserSession { Cdp = cdp };
            try
            {
                var context = await cdp.SendAsync("Target.createBrowserContext", new { disposeOnDetach = true }, cancellationToken: ct);
                session.BrowserContextId = context.Value<string>("browserContextId");
                var target = await cdp.SendAsync("Target.createTarget",
                    new { url = "about:blank", browserContextId = session.BrowserContextId }, cancellationToken: ct);
                var targetId = target.Value<string>("targetId");
                session.TargetId = targetId;
                var attached = await cdp.SendAsync("Target.attachToTarget",
                    new { targetId, flatten = true }, cancellationToken: ct);
                session.PageSessionId = attached.Value<string>("sessionId");

                await PageSendAsync(session, "Page.enable", null, ct);
                await PageSendAsync(session, "Network.enable", null, ct);
                await PageSendAsync(session, "Runtime.enable", null, ct);

                var version = await cdp.SendAsync("Browser.getVersion", cancellationToken: ct);
                var ua = version.Value<string>("userAgent") ?? "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
                ua = ua.Replace("HeadlessChrome", "Chrome");
                var majorMatch = Regex.Match(ua, @"Chrome/(\d+)\.");
                var major = majorMatch.Success ? majorMatch.Groups[1].Value : "120";
                await PageSendAsync(session, "Emulation.setUserAgentOverride", new
                {
                    userAgent = ua,
                    acceptLanguage = "zh-CN,zh;q=0.9",
                    platform = "Win32",
                    userAgentMetadata = new
                    {
                        brands = new object[]
                        {
                            new { brand = "Google Chrome", version = major },
                            new { brand = "Chromium", version = major },
                            new { brand = "Not_A Brand", version = "99" }
                        },
                        fullVersion = major + ".0.0.0",
                        platform = "Windows",
                        platformVersion = "10.0.0",
                        architecture = "x86",
                        model = "",
                        mobile = false
                    }
                }, ct);
                await PageSendAsync(session, "Emulation.setDeviceMetricsOverride",
                    new { width = ViewportWidth, height = ViewportHeight, deviceScaleFactor = 1, mobile = false }, ct);
                try
                {
                    await PageSendAsync(session, "Page.addScriptToEvaluateOnNewDocument", new
                    {
                        source = @"(() => {
  try { Object.defineProperty(Navigator.prototype, 'webdriver', { get: () => undefined }); } catch (e) {}
  try { Object.defineProperty(navigator, 'languages', { get: () => ['zh-CN', 'zh', 'en'] }); } catch (e) {}
  try { Object.defineProperty(navigator, 'plugins', { get: () => [1, 2, 3, 4, 5] }); } catch (e) {}
  if (!window.chrome) window.chrome = { runtime: {} };
})();"
                    }, ct);
                }
                catch { }

                // 把账号 Cookie 注入 .douyin.com 域，让创作者聊天页直接带登录态。
                var cookies = ParseCookies(cookieHeader);
                if (cookies.Count > 0)
                {
                    try
                    {
                        await PageSendAsync(session, "Network.setCookies", new { cookies }, ct);
                    }
                    catch (CdpException)
                    {
                        // 单个 Cookie 格式异常时逐个写入，尽量保留其余登录态
                        foreach (var c in cookies)
                        {
                            try { await PageSendAsync(session, "Network.setCookie", c, ct); } catch { }
                        }
                    }
                }

                var envChatUrl = Environment.GetEnvironmentVariable("DYSYNC_SPARK_CHAT_URL");
                var isEnvOverride = !string.IsNullOrWhiteSpace(envChatUrl);
                var chatCandidates = new List<string>();
                if (isEnvOverride) chatCandidates.Add(envChatUrl);
                else { chatCandidates.Add(DefaultChatUrl); chatCandidates.Add(DefaultCreatorChatUrl); }

                // 先访问抖音首页建立登录态与页面环境，再进入独立私信页；创作者私信页在部分环境会被安全拦截，因此作为备用入口。
                if (!isEnvOverride)
                {
                    try
                    {
                        var warmUrl = chatCandidates[0].Contains("creator.douyin.com", StringComparison.OrdinalIgnoreCase)
                            ? "https://creator.douyin.com/" : "https://www.douyin.com/";
                        await PageSendAsync(session, "Page.navigate", new { url = warmUrl }, ct);
                        await Task.Delay(2500, ct);
                    }
                    catch (CdpException) { }
                    catch (TimeoutException) { }
                }

                const string stateScript = @"(() => {
  const href = location.href || '';
  const sub = document.querySelector('#sub-app');
  const rows = document.querySelectorAll('[data-e2e=""conversation-item""], li.semi-list-item, [class*=""conversation-item""], [class*=""conversationItem""], [class*=""ConversationItem""]');
  const input = document.querySelector('[data-e2e=""msg-input""] [contenteditable=""true""], [class*=""chat-input-""][contenteditable=""true""], [class*=""chat-input-""] [contenteditable=""true""], [contenteditable=""true""][role=""textbox""], [data-slate-editor=""true""], .public-DraftEditor-content');
  const friendTab = Array.from(document.querySelectorAll('[role=""tab""], button, [class*=""tab""]'))
    .some(el => ((el.innerText || '').trim()) === '朋友私信');
  const body = (document.body && document.body.innerText ? document.body.innerText : '').slice(0, 1500);
  return {
    href, title: document.title || '', readyState: document.readyState,
    hasSub: !!sub, rows: rows.length, hasInput: !!input, friendTab, body,
    bodyLength: (document.body && document.body.innerText ? document.body.innerText.length : 0)
  };
})()";

                var finalReason = "页面加载超时";
                var finalDiag = "";
                for (var urlIndex = 0; urlIndex < chatCandidates.Count; urlIndex++)
                {
                    var currentChatUrl = chatCandidates[urlIndex];
                    try { await PageSendAsync(session, "Page.navigate", new { url = currentChatUrl }, ct); }
                    catch (CdpException) { }

                    // 等待会话列表或聊天输入框出现，同时识别登录失效、证书/网络错误与空白页
                    var started = DateTime.UtcNow;
                    var deadline = started.AddSeconds(urlIndex == 0 ? 35 : 25);
                    var sawSubApp = false;
                    var reloaded = false;
                    var reentered = false;
                    var lastReason = "页面加载超时";
                    var lastDiag = "";
                    while (DateTime.UtcNow < deadline)
                    {
                        ct.ThrowIfCancellationRequested();
                        await Task.Delay(1000, ct);
                        var state = await EvalObjectAsync(session, stateScript, ct);
                        if (state == null) continue;
                        var href = state.Value<string>("href") ?? string.Empty;
                        var title = state.Value<string>("title") ?? string.Empty;
                        var body = state.Value<string>("body") ?? string.Empty;
                        lastDiag = $"当前地址：{SafeDiagUrl(href)}，标题：{title}，页面内容：{ShortDiag(body)}";

                        if (href.StartsWith("chrome-error://", StringComparison.OrdinalIgnoreCase))
                        {
                            lastReason = "浏览器无法打开抖音页面（证书或网络错误），请检查飞牛服务器网络";
                            break;
                        }
                        if (href.Contains("sso.douyin.com", StringComparison.OrdinalIgnoreCase) || href.Contains("/login", StringComparison.OrdinalIgnoreCase)
                            || href.Contains("passport", StringComparison.OrdinalIgnoreCase)
                            || (body.Contains("扫码登录") && (body.Contains("验证码登录") || body.Contains("密码登录"))) || body.Contains("验证码登录/注册"))
                        {
                            lastReason = "抖音登录状态已失效，请先到抖音授权页重新扫码登录";
                            break;
                        }
                        var rows = state.Value<int?>("rows") ?? 0;
                        var hasInput = state.Value<bool?>("hasInput") == true;
                        var hasSub = state.Value<bool?>("hasSub") == true;
                        var friendTab = state.Value<bool?>("friendTab") == true;
                        if (hasSub) sawSubApp = true;
                        if (rows > 0 || hasInput || (hasSub && friendTab))
                        {
                            await Task.Delay(1500, ct);
                            return session;
                        }
                        if (body.Contains("页面暂时无法打开") || body.Contains("为保护账号安全") || body.Contains("安全验证") || body.Contains("完成验证") || body.Contains("操作频繁"))
                        {
                            lastReason = body.Contains("页面暂时无法打开") || body.Contains("为保护账号安全")
                                ? "抖音安全验证拦截了聊天页，请稍后重试或检查账号登录状态"
                                : "抖音要求完成安全验证，请先在浏览器中打开抖音聊天页处理后再试";
                            break;
                        }

                        var elapsed = DateTime.UtcNow - started;
                        // 页面跳到站内其它路由（如首页）时，重新进入当前聊天路由一次
                        if (!reentered && elapsed.TotalSeconds >= 8 && href.Contains("douyin.com", StringComparison.OrdinalIgnoreCase)
                            && !href.Contains("/chat", StringComparison.OrdinalIgnoreCase) && !href.Contains("/following/chat", StringComparison.OrdinalIgnoreCase))
                        {
                            reentered = true;
                            try { await PageSendAsync(session, "Page.navigate", new { url = currentChatUrl }, ct); } catch (CdpException) { }
                            continue;
                        }
                        // 空白 SPA 或一直未挂载聊天界面：刷新同一页面一次
                        if (!reloaded && elapsed.TotalSeconds >= 16 && !hasSub && rows == 0 && !hasInput
                            && (string.IsNullOrWhiteSpace(body) || href.Contains("douyin.com", StringComparison.OrdinalIgnoreCase)))
                        {
                            reloaded = true;
                            try { await PageSendAsync(session, "Page.reload", new { ignoreCache = true }, ct); } catch (CdpException) { }
                            deadline = DateTime.UtcNow.AddSeconds(20);
                        }
                    }
                    if (sawSubApp)
                        lastReason = "已打开抖音页面，但未检测到可用的会话列表或聊天输入框（可能是页面改版、账号未开通私信或当前无好友会话）";
                    else if (lastReason == "页面加载超时" && !string.IsNullOrEmpty(lastDiag))
                        lastReason = "页面加载超时（" + lastDiag + "，可能是登录失效、网络异常或页面改版）";
                    finalReason = lastReason;
                    finalDiag = lastDiag;

                    // 登录失效或证书错误时无需再试备用入口；其它失败（尤其创作者页安全拦截）尝试备用入口一次
                    if (lastReason.Contains("登录状态已失效") || lastReason.Contains("证书或网络错误")) break;
                }
                throw new InvalidOperationException(finalReason);
            }
            catch
            {
                await session.DisposeAsync();
                throw;
            }
        }

        private static List<object> ParseCookies(string header)
        {
            var result = new List<object>();
            var sanitized = DouyinWebSigner.SanitizeCookieString(header ?? string.Empty);
            foreach (var part in sanitized.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var idx = part.IndexOf('=');
                if (idx <= 0) continue;
                var name = part[..idx].Trim();
                var value = part[(idx + 1)..].Trim();
                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(value)) continue;
                if (name.StartsWith("__Host-", StringComparison.OrdinalIgnoreCase)) continue;
                result.Add(new
                {
                    name,
                    value,
                    domain = ".douyin.com",
                    path = "/",
                    secure = true,
                    httpOnly = false
                });
            }
            return result;
        }

        private async Task ScanAndSendAsync(BrowserSession session, Dictionary<string, SparkSendItem> pending,
            List<SparkSendOutcome> outcomes, CancellationToken ct)
        {
            if (pending.Count == 0) return;

            // 私信页默认可能停留在“群消息”等其它标签，先切到“朋友私信”
            var tabClick = await EvalObjectAsync(session, @"(() => {
  const visible = el => { const r = el.getBoundingClientRect(); return r.width > 0 && r.height > 0; };
  const all = Array.from(document.querySelectorAll('[role=""tab""], button, [class*=""tab""]'))
    .filter(el => visible(el) && ((el.innerText || '').trim()) === '朋友私信');
  if (!all.length) return { found: false };
  const el = all[all.length - 1];
  const r = el.getBoundingClientRect();
  return { found: true, x: r.left + r.width / 2, y: r.top + r.height / 2 };
})()", ct);
            if (tabClick != null && tabClick.Value<bool?>("found") == true)
            {
                await ClickAsync(session, tabClick.Value<double?>("x") ?? 100, tabClick.Value<double?>("y") ?? 100, ct);
                await Task.Delay(1800, ct);
            }

            // 回到会话列表顶部
            await EvalObjectAsync(session, @"(() => {
  const c = findConversationContainer();
  if (c) c.scrollTop = 0;
  return { ok: !!c };
  function findConversationContainer() {
    const direct = document.querySelector('.conversationConversationListwrapper');
    if (direct) return direct;
    const row = document.querySelector('[data-e2e=""conversation-item""], [data-e2e*=""conversation-item""], .conversationConversationItemwrapper, [class*=""conversation-item""], [class*=""conversationItem""], li.semi-list-item');
    if (!row) return null;
    let p = row.parentElement;
    while (p && p !== document.body) {
      const st = getComputedStyle(p);
      if ((st.overflowY === 'auto' || st.overflowY === 'scroll') && p.scrollHeight > p.clientHeight + 8) return p;
      p = p.parentElement;
    }
    return row.parentElement;
  }
})()", ct);
            await Task.Delay(900, ct);

            var stagnant = 0;
            var maxSteps = 160;
            var deadline = DateTime.UtcNow.AddMinutes(6);
            for (var step = 0; step < maxSteps && pending.Count > 0 && DateTime.UtcNow < deadline; step++)
            {
                ct.ThrowIfCancellationRequested();
                var listing = await GetVisibleRowsAsync(session, ct);
                if (listing == null || listing.Count == 0)
                {
                    await Task.Delay(700, ct);
                    stagnant++;
                    if (stagnant >= 6) break;
                    continue;
                }

                var matched = false;
                RowInfo hitRow = null;
                SparkSendItem hitItem = null;
                foreach (var row in listing)
                {
                    var key = NormalizeName(row.Name);
                    if (!string.IsNullOrEmpty(key) && pending.TryGetValue(key, out var exactItem))
                    {
                        hitRow = row; hitItem = exactItem; break;
                    }
                }
                if (hitItem == null)
                {
                    // 列表显示名可能带后缀/标点、徽章，或标题节点没取到完整昵称：再用整行文本兜底匹配
                    foreach (var row in listing)
                    {
                        var candidate = pending.Values.FirstOrDefault(p =>
                            NamesEquivalent(p.FriendName, row.Name)
                            || (!string.IsNullOrWhiteSpace(row.FullText) && NormalizeName(row.FullText).Contains(NormalizeName(p.FriendName))));
                        if (candidate != null) { hitRow = row; hitItem = candidate; break; }
                    }
                }
                if (hitItem != null && hitRow != null)
                {
                    var matchedKey = NormalizeName(hitItem.FriendName);
                    pending.Remove(matchedKey);
                    matched = true;
                    var selected = await SelectAndSendAsync(session, hitRow, hitItem, ct);
                    outcomes.Add(new SparkSendOutcome { Item = hitItem, Success = selected.Ok, Skipped = selected.Skipped, Error = selected.Error });
                    await Task.Delay(1200, ct);
                    continue;
                }
                if (matched)
                {
                    stagnant = 0;
                    continue;
                }

                var scrolled = await ScrollConversationListAsync(session, ct);
                if (!scrolled) stagnant++;
                else stagnant = 0;
                await Task.Delay(stagnant > 0 ? 900 : 550, ct);
                if (stagnant >= 4) break;
            }
        }

        private sealed class RowInfo
        {
            public string Name { get; set; }
            public string FullText { get; set; }
            public double X { get; set; }
            public double Y { get; set; }
        }

        private async Task<List<RowInfo>> GetVisibleRowsAsync(BrowserSession session, CancellationToken ct)
        {
            var token = await EvalTokenAsync(session, @"(() => {
  const rows = Array.from(document.querySelectorAll('[data-e2e=""conversation-item""], [data-e2e*=""conversation-item""], .conversationConversationItemwrapper, [class*=""conversation-item""], [class*=""conversationItem""], li.semi-list-item'));
  const out = [];
  const seen = new Set();
  for (const r of rows) {
    const rect = r.getBoundingClientRect();
    if (rect.width <= 0 || rect.height <= 0) continue;
    if (rect.bottom <= 0 || rect.top >= window.innerHeight) continue;
    const cx = rect.left + Math.min(rect.width / 2, 120);
    const cy = rect.top + Math.min(rect.height / 2, 36);
    const hit = document.elementFromPoint(cx, cy);
    if (!hit || !(r === hit || r.contains(hit))) continue;
    const titleEl = r.querySelector('.conversationConversationItemtitle, [class*=""item-header-name-""], [class*=""ConversationItemtitle""]');
    let name = (titleEl ? titleEl.innerText : '').trim().split('\n')[0].trim();
    if (!name) name = (r.innerText || '').trim().split('\n')[0].trim();
    if (!name) continue;
    const k = name + '|' + Math.round(rect.top);
    if (seen.has(k)) continue;
    seen.add(k);
    out.push({ name, text: (r.innerText || '').trim(), x: cx, y: cy });
  }
  return out;
})()", ct);
            var result = new List<RowInfo>();
            if (token is JArray arr)
            {
                foreach (var t in arr)
                {
                    if (t is JObject o)
                    {
                        var name = o.Value<string>("name");
                        if (!string.IsNullOrWhiteSpace(name))
                            result.Add(new RowInfo { Name = name.Trim(), FullText = o.Value<string>("text") ?? string.Empty, X = o.Value<double?>("x") ?? 0, Y = o.Value<double?>("y") ?? 0 });
                    }
                }
            }
            return result;
        }

        private async Task<bool> ScrollConversationListAsync(BrowserSession session, CancellationToken ct)
        {
            var token = await EvalTokenAsync(session, @"(() => {
  function findContainer() {
    const direct = document.querySelector('.conversationConversationListwrapper');
    if (direct) return direct;
    const row = document.querySelector('[data-e2e=""conversation-item""], [data-e2e*=""conversation-item""], .conversationConversationItemwrapper, [class*=""conversation-item""], [class*=""conversationItem""], li.semi-list-item');
    if (!row) return null;
    let p = row.parentElement;
    while (p && p !== document.body) {
      const st = getComputedStyle(p);
      if ((st.overflowY === 'auto' || st.overflowY === 'scroll') && p.scrollHeight > p.clientHeight + 8) return p;
      p = p.parentElement;
    }
    return row.parentElement;
  }
  const c = findContainer();
  if (!c) return { changed: false };
  const before = c.scrollTop;
  const step = Math.max(160, Math.floor(c.clientHeight * 0.72));
  c.scrollTop = before + step;
  c.dispatchEvent(new Event('scroll', { bubbles: true }));
  return { changed: c.scrollTop > before + 2, before, after: c.scrollTop, max: c.scrollHeight };
})()", ct);
            if (token is JObject o)
                return o.Value<bool?>("changed") == true;
            return false;
        }

        private async Task<(bool Ok, string Error, bool Skipped)> SelectAndSendAsync(BrowserSession session, RowInfo row, SparkSendItem item, CancellationToken ct)
        {
            if (row == null) return (false, "无法定位好友会话", false);
            // 列表可见时行坐标已经确认能命中该行，直接点击后核对聊天标题再发送。
            // 抖音会话列表可能显示备注名，点开后聊天标题显示真实昵称，这里带上点击行文本与前一个标题用于确认确实切换了会话。
            var previousHeader = await ReadChatHeaderAsync(session, ct);
            await ClickAsync(session, row.X, row.Y, ct);
            await Task.Delay(1400, ct);
            return await SendInOpenChatAsync(session, item.FriendName, item.Message, ct, item.AlternateName, row.FullText ?? row.Name, previousHeader);
        }

        /// <summary>
        /// 在抖音聊天页左侧搜索框按昵称查找好友并进入会话发送；用于会话列表未加载到该好友的情况。
        /// </summary>
        private async Task<(bool Handled, bool Success, bool Skipped, string Error)> SearchAndSendAsync(BrowserSession session, SparkSendItem item, CancellationToken ct)
        {
            var friendName = item.FriendName;
            var keywords = new List<string>();
            void AddKeyword(string value)
            {
                if (string.IsNullOrWhiteSpace(value)) return;
                if (!keywords.Any(k => string.Equals(k, value, StringComparison.OrdinalIgnoreCase))) keywords.Add(value);
            }
            AddKeyword(friendName);
            AddKeyword(NormalizeLooseName(friendName));
            if (!string.IsNullOrWhiteSpace(item.AlternateName))
            {
                AddKeyword(item.AlternateName);
                AddKeyword(NormalizeLooseName(item.AlternateName));
            }

            string lastDiag = null;
            foreach (var keyword in keywords)
            {
                var setResult = await EvalObjectAsync(session, @"((name) => {
  const sels = ['input.semi-input[placeholder=""搜索""][type=""text""]', 'input.semi-input[placeholder=""搜索""]', 'input[placeholder=""搜索""]', '.searchSearchInputinput_box input', '.LeftPanelHeadersearch input'];
  const vis = el => { const r = el.getBoundingClientRect(); const st = getComputedStyle(el); return r.width > 0 && r.height > 0 && st.display !== 'none' && st.visibility !== 'hidden'; };
  let input = null;
  for (const sel of sels) { try { const el = document.querySelector(sel); if (el && vis(el)) { input = el; break; } } catch (e) {} }
  if (!input) {
    input = Array.from(document.querySelectorAll('input')).find(el => vis(el) && (/搜索|search/i.test((el.placeholder || '') + ' ' + (el.className || '')) || el.getBoundingClientRect().left < 380 && /input/i.test(el.className || '') && (el.type || 'text') !== 'hidden'));
  }
  if (!input) return { ok: false, reason: '未找到聊天页搜索框，可能是页面改版或当前页面不是私信页' };
  const setter = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value').set;
  input.focus();
  const lastVal = input.value;
  setter.call(input, '');
  if (input._valueTracker) { try { input._valueTracker.setValue(lastVal); } catch (e) {} }
  input.dispatchEvent(new Event('input', { bubbles: true }));
  input.dispatchEvent(new Event('change', { bubbles: true }));
  setter.call(input, name);
  if (input._valueTracker) { try { input._valueTracker.setValue(''); } catch (e) {} }
  try { input.dispatchEvent(new InputEvent('input', { bubbles: true, cancelable: true, data: name, inputType: 'insertText' })); } catch (e) { input.dispatchEvent(new Event('input', { bubbles: true })); }
  input.dispatchEvent(new Event('change', { bubbles: true }));
  return { ok: true };
})(" + JsString(keyword) + ")", ct);
                if (setResult == null || setResult.Value<bool?>("ok") != true)
                    return (false, false, false, setResult?.Value<string>("reason") ?? "未找到聊天页搜索框");

                var deadline = DateTime.UtcNow.AddSeconds(18);
                var keywordStarted = DateTime.UtcNow;
                var retyped = false;
                while (DateTime.UtcNow < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(350, ct);
                    // 部分账号页面只响应真实键盘输入，合成 input 事件 2.5 秒无结果时改用真实点击+输入重试
                    if (!retyped && (DateTime.UtcNow - keywordStarted).TotalSeconds >= 2.5)
                    {
                        retyped = true;
                        await RetypeSearchKeywordAsync(session, keyword, ct);
                    }
                    var result = await EvalObjectAsync(session, @"((targetName) => {
  const norm = s => (s || '').replace(/ /g, ' ').replace(/\s+/g, ' ').trim();
  const loose = s => norm(s).replace(/[\s\.。·•~～!！]+$/g, '');
  const visible = el => { const r = el.getBoundingClientRect(); const st = getComputedStyle(el); return r.width > 0 && r.height > 0 && st.display !== 'none' && st.visibility !== 'hidden'; };
  // 按选择器优先级取第一组可见按钮，避免把带 chat_btn 类名的整行容器也当成按钮点
  let btns = [];
  for (const sel of ['div[class*=""SearchPanelitemchat_btn""]', '[class*=""chat_btn""]', '[class*=""SearchPanel""] [class*=""btn""]']) {
    const list = Array.from(document.querySelectorAll(sel)).filter(visible);
    if (list.length) { btns = list; break; }
  }
  if (!btns.length) {
    // 页面改版兜底：按文字找左侧搜索结果里的「聊天 / 发消息 / 私信」小按钮，不依赖 class 名
    const leftLimit = Math.min(560, window.innerWidth);
    btns = Array.from(document.querySelectorAll('button, a, div, span')).filter(el => {
      if (!visible(el)) return false;
      const txt = norm(el.innerText || el.textContent || '');
      if (!['聊天', '发消息', '私信', '发消息给他'].includes(txt)) return false;
      const r = el.getBoundingClientRect();
      if (r.left > leftLimit || r.width > 140 || r.height > 56) return false;
      return !Array.from(el.children).some(c => norm(c.innerText || c.textContent || '') === txt);
    });
  }
  const tNorm = norm(targetName), tLoose = loose(targetName);
  let chosen = null;
  for (const b of btns) {
    const txt = norm(b.innerText || b.textContent || '');
    if (!(txt === '聊天' || txt === '发消息' || txt.includes('聊天') || txt.includes('发消息') || (b.className || '').includes('chat_btn'))) continue;
    let container = b, p = b;
    for (let i = 0; i < 9 && p; i++) {
      p = p.parentElement;
      if (p && /SearchPanelitem|search-result|result|user-item/i.test(p.className || '')) { container = p; break; }
      if (p && norm(p.innerText || '').length < 240 && (norm(p.innerText || '').includes(tNorm) || loose(p.innerText || '').includes(tLoose))) { container = p; break; }
    }
    const ct = norm(container.innerText || '');
    if (ct.includes(tNorm) || loose(ct).includes(tLoose)) { chosen = b; break; }
  }
  if (!chosen && btns.length === 1) {
    const only = btns[0];
    let container = only, p = only;
    for (let i = 0; i < 9 && p; i++) { p = p.parentElement; if (p && norm(p.innerText || '').length < 260) container = p; }
    const ct = norm(container.innerText || '');
    if (ct.includes(tNorm) || loose(ct).includes(tLoose)) chosen = only;
  }
  if (!chosen) {
    // 有些版本搜索结果没有独立「聊天」按钮，点击结果项本身进入会话
    const items = Array.from(document.querySelectorAll('[class*=""SearchPanelitem""], [class*=""search-result""], [class*=""SearchResult""]')).filter(visible);
    for (const it of items) {
      const ct = norm(it.innerText || '');
      if (ct.includes(tNorm) || loose(ct).includes(tLoose)) { chosen = it; break; }
    }
  }
  if (!chosen) {
    // 页面改版兜底：在左侧搜索结果区按可见文字直接找包含目标昵称的最小点击块
    const leftLimit = Math.min(560, window.innerWidth);
    const cands = Array.from(document.querySelectorAll('[role=""button""], li, a, div, span')).filter(el => {
      if (!visible(el)) return false;
      if (el.tagName === 'INPUT' || (el.querySelector && el.querySelector('input'))) return false;
      const txt = norm(el.innerText || el.textContent || '');
      if (!(txt.includes(tNorm) || loose(txt).includes(tLoose))) return false;
      const r = el.getBoundingClientRect();
      return r.left < leftLimit && r.width > 20 && r.width < 520 && r.height > 16 && r.height < 160;
    }).sort((a, b) => {
      const ar = a.getBoundingClientRect(), br = b.getBoundingClientRect();
      return ar.width * ar.height - br.width * br.height;
    });
    if (cands.length) {
      // 取足够大的行容器而不是昵称文字本身，避免点到文字不可点击
      let target = cands[0];
      for (const c of cands) {
        const r = c.getBoundingClientRect();
        if (r.width >= 160 && r.height >= 36) { target = c; break; }
      }
      chosen = target;
    }
  }
  if (!chosen && btns.length) {
    // 搜索关键词精确匹配时，如果页面上只有一个可见聊天按钮，直接进入并由聊天标题校验兜底
    const first = btns[0];
    let container = first, p = first;
    for (let i = 0; i < 9 && p; i++) { p = p.parentElement; if (p && norm(p.innerText || '').length < 300) container = p; }
    const ct = norm(container.innerText || '');
    if (btns.length === 1 && (ct.includes(tNorm) || loose(ct).includes(tLoose))) chosen = first;
  }
  if (!chosen) {
    const visibleItems = Array.from(document.querySelectorAll('[class*=""SearchPanel""], [class*=""search-result""], [class*=""SearchResult""]'))
      .filter(visible).map(x => norm(x.innerText || '').slice(0, 80)).filter(Boolean).slice(0, 3);
    return { found: false, btns: btns.length, diag: visibleItems.join(' | ').slice(0, 240) };
  }
  const r = chosen.getBoundingClientRect();
  // 记录被点击结果行的文字，用于核对打开后的聊天标题（抖音搜索按备注命中时，结果/标题可能显示真实昵称）
  let row = chosen, rowText = '';
  for (let i = 0; i < 6 && row; i++) {
    const t = norm(row.innerText || row.textContent || '');
    if (t && t.length <= 300) rowText = t;
    if (t.length > 0 && t.length <= 300 && (t.includes(tNorm) || loose(t).includes(tLoose))) break;
    row = row.parentElement;
  }
  return { found: true, x: r.left + r.width / 2, y: r.top + r.height / 2, rowText };
})(" + JsString(keyword) + ")", ct);
                    if (result != null && result.Value<bool?>("found") == true)
                    {
                        var previousHeader = await ReadChatHeaderAsync(session, ct);
                        var rowText = result.Value<string>("rowText");
                        if (string.IsNullOrWhiteSpace(rowText)) rowText = keyword;
                        await ClickAsync(session, result.Value<double?>("x") ?? 100, result.Value<double?>("y") ?? 100, ct);
                        await Task.Delay(1800, ct);
                        var sent = await SendInOpenChatAsync(session, friendName, item.Message, ct, item.AlternateName, rowText, previousHeader);
                        return (true, sent.Ok, sent.Skipped, sent.Error);
                    }
                    if (result != null && !string.IsNullOrWhiteSpace(result.Value<string>("diag"))) lastDiag = result.Value<string>("diag");
                }
            }
            if (!string.IsNullOrWhiteSpace(lastDiag))
                return (false, false, false, $"未在聊天列表或搜索中找到该好友的可点击聊天入口（搜索结果：{lastDiag}）");
            return (false, false, false, "未在聊天列表或搜索中找到该好友（需要互相关注或可私信，请核对好友昵称是否与抖音一致）");
        }

        private async Task<(bool Ok, string Error, bool Skipped)> SendViaProfileAsync(BrowserSession session, SparkSendItem item, CancellationToken ct)
        {
            try
            {
                Log.Information("续火花搜索失败，改从主页私信兜底 target={Friend}", item.FriendName);
                var profileTemplate = Environment.GetEnvironmentVariable("DYSYNC_SPARK_PROFILE_URL");
                var url = !string.IsNullOrWhiteSpace(profileTemplate)
                    ? profileTemplate.Replace("{secUid}", Uri.EscapeDataString(item.SecUid))
                    : "https://www.douyin.com/user/" + Uri.EscapeDataString(item.SecUid);
                try { await PageSendAsync(session, "Page.navigate", new { url }, ct); }
                catch (CdpException) { }

                // 主页是重前端页面，3.5 秒经常还没渲染出「私信」按钮；
                // 改为最多等待 15 秒轮询，并用页面内直接 click() 避开浮层/坐标偏差。
                bool clickedDm = false;
                double dmX = 0, dmY = 0;
                string profileDiag = "";
                for (var attempt = 0; attempt < 30 && !clickedDm; attempt++)
                {
                    await Task.Delay(500, ct);
                    var clickRes = await EvalObjectAsync(session, @"(() => {
  const norm = s => (s || '').replace(/\u00a0/g, ' ').replace(/\s+/g, ' ').trim();
  const visible = el => { const r = el.getBoundingClientRect(); const st = getComputedStyle(el); return r.width > 0 && r.height > 0 && st.display !== 'none' && st.visibility !== 'hidden'; };
  const labels = ['私信', '发私信', '发消息', '私信ta', '私信TA', '发私信给他', '发私信给她'];
  const all = Array.from(document.querySelectorAll('button, [role=""button""], a, div, span')).filter(el => {
    if (!visible(el)) return false;
    const txt = norm(el.innerText || el.textContent || '');
    if (!labels.includes(txt)) return false;
    const r = el.getBoundingClientRect();
    if (r.width > 240 || r.height > 80 || r.width < 20 || r.height < 16) return false;
    return !Array.from(el.children).some(c => labels.includes(norm(c.innerText || c.textContent || '')));
  });
  // 主页资料区的「私信」按钮优先（位于资料栏；不是右上角全局私信入口）
  let cands = all.filter(el => { const r = el.getBoundingClientRect(); return r.left > 80 && r.top > 50 && r.top < 700; });
  if (!cands.length) cands = all;
  if (!cands.length) return { found: false, url: location.href, text: norm(document.body ? document.body.innerText : '').slice(0, 160) };
  cands.sort((a, b) => { const ar = a.getBoundingClientRect(), br = b.getBoundingClientRect(); return ar.width * ar.height - br.width * br.height; });
  const el = cands[0];
  try { el.scrollIntoView({ block: 'center', behavior: 'instant' }); } catch (e) {}
  const r = el.getBoundingClientRect();
  return { found: true, x: r.left + r.width / 2, y: r.top + r.height / 2 };
})()", ct);
                    if (clickRes != null && clickRes.Value<bool?>("found") == true)
                    {
                        clickedDm = true;
                        dmX = clickRes.Value<double?>("x") ?? 0;
                        dmY = clickRes.Value<double?>("y") ?? 0;
                        Log.Information("续火花已通过主页资料区「私信」按钮进入会话 target={Friend}", item.FriendName);
                    }
                    else if (attempt == 8 && clickRes != null)
                    {
                        // 8 次仍未出现按钮时，尝试滚回顶部（有时页面停在视频网格处）
                        await EvalObjectAsync(session, "(() => { window.scrollTo(0, 0); return { ok: true }; })()", ct);
                    }
                    if (attempt == 29 && clickRes != null)
                        profileDiag = clickRes.Value<string>("url") ?? "";
                }
                if (!clickedDm)
                    return (false, $"聊天搜索未找到，且博主主页上也没有「私信」按钮（主页地址：{profileDiag}，可能未互相关注/主页未加载完成/触发登录验证）", false);
                // 用真实鼠标事件点击，保证浏览器把这次点击当作可信用户手势（否则新开聊天窗口可能被拦截）
                await ClickAsync(session, dmX, dmY, ct);

                var targetsBeforeClick = new HashSet<string>(StringComparer.Ordinal);
                try
                {
                    var targetsResp = await session.Cdp.SendAsync("Target.getTargets", cancellationToken: ct);
                    foreach (var t in targetsResp.Value<JArray>("targetInfos") ?? new JArray())
                    {
                        var tid = t.Value<string>("targetId");
                        if (!string.IsNullOrWhiteSpace(tid)) targetsBeforeClick.Add(tid);
                    }
                }
                catch { }

                await Task.Delay(2500, ct);

                // 点私信后可能在当前页弹出聊天框，也可能新开标签页，两种情况都检查
                await TryAttachNewChatTabAsync(session, ct, targetsBeforeClick);
                // 先等 4 秒看真实点击是否生效；没有反应时再用页面内 click() 兜底一次
                var inputBox = await WaitForChatInputAsync(session, ct, 4);
                if (inputBox == null)
                {
                    await EvalObjectAsync(session, @"(() => {
  const norm = s => (s || '').replace(/\u00a0/g, ' ').replace(/\s+/g, ' ').trim();
  const visible = el => { const r = el.getBoundingClientRect(); const st = getComputedStyle(el); return r.width > 0 && r.height > 0 && st.display !== 'none' && st.visibility !== 'hidden'; };
  const labels = ['私信', '发私信', '发消息', '私信ta', '私信TA'];
  const all = Array.from(document.querySelectorAll('button, [role=""button""], a, div, span')).filter(el => visible(el) && labels.includes(norm(el.innerText || el.textContent || '')) && !Array.from(el.children).some(c => labels.includes(norm(c.innerText || c.textContent || ''))));
  if (all.length) { all.sort((a,b)=>{const ar=a.getBoundingClientRect(),br=b.getBoundingClientRect();return ar.width*ar.height-br.width*br.height;}); all[0].click(); return { clicked: true }; }
  return { clicked: false };
})()", ct);
                    inputBox = await WaitForChatInputAsync(session, ct, 12);
                }
                if (inputBox == null)
                {
                    var diag = await EvalStringAsync(session, @"(() => { const b = document.body ? document.body.innerText : ''; return (location.href || '') + ' | ' + (document.title || '') + ' | ' + b.replace(/\s+/g, ' ').slice(0, 120); })()", ct);
                    return (false, $"已打开主页并点击「私信」，但未出现聊天输入框（当前页：{diag}）", false);
                }

                // 主页是通过目标 sec_uid 打开的，再点的资料区「私信」按钮，弹出的就是她的会话；
                // 聊天标题可能显示真实昵称（如备注「常态.」、标题「贫婕靖」），这里不再用标题拦截。
                return await SendInOpenChatAsync(session, item.FriendName, item.Message, ct, item.AlternateName, item.FriendName, null);
            }
            catch (OperationCanceledException) { throw; }
            catch (CdpException ex)
            {
                Log.Debug(ex, "续火花主页私信兜底失败");
                return (false, "主页私信兜底失败：" + ex.Message, false);
            }
            catch (TimeoutException)
            {
                return (false, "主页私信兜底超时，请稍后重试", false);
            }
        }

        private async Task<bool> TryAttachNewChatTabAsync(BrowserSession session, CancellationToken ct, HashSet<string> existingTargetIds = null)
        {
            try
            {
                var targets = await session.Cdp.SendAsync("Target.getTargets", cancellationToken: ct);
                var list = targets.Value<JArray>("targetInfos") ?? new JArray();
                var candidates = list
                    .Where(t => string.Equals(t.Value<string>("type"), "page", StringComparison.OrdinalIgnoreCase))
                    .Where(t =>
                    {
                        var id = t.Value<string>("targetId") ?? string.Empty;
                        var url = t.Value<string>("url") ?? string.Empty;
                        if (string.Equals(id, session.TargetId, StringComparison.Ordinal) || url.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) return false;
                        if (existingTargetIds != null && existingTargetIds.Contains(id)) return false;
                        return url.Contains("douyin.com", StringComparison.OrdinalIgnoreCase);
                    })
                    .OrderByDescending(t => (t.Value<string>("url") ?? string.Empty).Contains("/chat", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var candidate = candidates.FirstOrDefault();
                if (candidate == null) return false;
                var newTargetId = candidate.Value<string>("targetId");
                var attached = await session.Cdp.SendAsync("Target.attachToTarget", new { targetId = newTargetId, flatten = true }, cancellationToken: ct);
                var newSessionId = attached.Value<string>("sessionId");
                if (string.IsNullOrWhiteSpace(newSessionId)) return false;
                session.TargetId = newTargetId;
                session.PageSessionId = newSessionId;
                await PageSendAsync(session, "Page.enable", null, ct);
                await PageSendAsync(session, "Runtime.enable", null, ct);
                await PageSendAsync(session, "Emulation.setDeviceMetricsOverride", new { width = ViewportWidth, height = ViewportHeight, deviceScaleFactor = 1, mobile = false }, ct);
                await Task.Delay(1200, ct);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private async Task RetypeSearchKeywordAsync(BrowserSession session, string keyword, CancellationToken ct)
        {
            try
            {
                var box = await EvalObjectAsync(session, @"(() => {
  const sels = ['input.semi-input[placeholder=""搜索""][type=""text""]', 'input.semi-input[placeholder=""搜索""]', 'input[placeholder=""搜索""]', '.searchSearchInputinput_box input', '.LeftPanelHeadersearch input'];
  const vis = el => { const r = el.getBoundingClientRect(); const st = getComputedStyle(el); return r.width > 0 && r.height > 0 && st.display !== 'none' && st.visibility !== 'hidden'; };
  let input = null;
  for (const sel of sels) { try { const el = document.querySelector(sel); if (el && vis(el)) { input = el; break; } } catch (e) {} }
  if (!input) input = Array.from(document.querySelectorAll('input')).find(el => vis(el) && (/搜索|search/i.test((el.placeholder || '') + ' ' + (el.className || '')) || (el.getBoundingClientRect().left < 380 && /input/i.test(el.className || '') && (el.type || 'text') !== 'hidden')));
  if (!input) return { found: false };
  input.focus();
  const r = input.getBoundingClientRect();
  return { found: true, x: r.left + r.width / 2, y: r.top + r.height / 2 };
})()", ct);
                if (box == null || box.Value<bool?>("found") != true) return;
                await ClickAsync(session, box.Value<double?>("x") ?? 100, box.Value<double?>("y") ?? 100, ct);
                await Task.Delay(200, ct);
                // Ctrl+A 全选，退格清空，再以真实输入写入关键词
                await PageSendAsync(session, "Input.dispatchKeyEvent", new { type = "keyDown", modifiers = 2, key = "a", code = "KeyA", windowsVirtualKeyCode = 65, nativeVirtualKeyCode = 65 }, ct);
                await PageSendAsync(session, "Input.dispatchKeyEvent", new { type = "keyUp", modifiers = 2, key = "a", code = "KeyA", windowsVirtualKeyCode = 65, nativeVirtualKeyCode = 65 }, ct);
                await Task.Delay(120, ct);
                await PageSendAsync(session, "Input.dispatchKeyEvent", new { type = "keyDown", key = "Backspace", code = "Backspace", windowsVirtualKeyCode = 8, nativeVirtualKeyCode = 8 }, ct);
                await PageSendAsync(session, "Input.dispatchKeyEvent", new { type = "keyUp", key = "Backspace", code = "Backspace", windowsVirtualKeyCode = 8, nativeVirtualKeyCode = 8 }, ct);
                await Task.Delay(120, ct);
                await PageSendAsync(session, "Input.insertText", new { text = keyword }, ct);
            }
            catch (CdpException ex) { Log.Debug(ex, "续火花搜索框真实输入重试失败"); }
            catch (TimeoutException ex) { Log.Debug(ex, "续火花搜索框真实输入重试超时"); }
        }

        private async Task<(bool Ok, string Error, bool Skipped)> SendInOpenChatAsync(BrowserSession session, string friendName, string message, CancellationToken ct, string alternateName = null, string clickedRowText = null, string previousHeader = null)
        {
            // 等待输入框出现并聚焦
            var inputBox = await WaitForChatInputAsync(session, ct, 10);
            if (inputBox == null)
                return (false, "点击好友后未出现聊天输入框（可能是账号登录失效、对方无法私信或页面改版）", false);
            // 核对当前聊天窗口标题，尽量避免点击未生效时把消息发给上一个会话
            var headerName = await ReadChatHeaderAsync(session, ct);
            // 按备注名搜索时，结果行显示备注名，但打开会话后标题可能是对方真实昵称。
            // 只要点击前会话标题确实发生了切换，且点击行匹配到了目标关键词，就认可这个新标题。
            var headerChangedAfterMatchedClick = !string.IsNullOrWhiteSpace(headerName)
                && !string.IsNullOrWhiteSpace(clickedRowText)
                && !string.Equals((previousHeader ?? string.Empty).Trim(), headerName.Trim(), StringComparison.OrdinalIgnoreCase);
            // 列表点击/搜索命中的行本身就是按目标昵称/备注名筛出来的；抖音会话列表显示备注名、点开后标题显示真实昵称属于正常情况。
            var clickedText = NormalizeName(clickedRowText);
            var matchedClick = !string.IsNullOrEmpty(clickedText)
                && (clickedText.Contains(NormalizeName(friendName)) || NormalizeLooseName(clickedText).Contains(NormalizeLooseName(friendName)));
            if (headerChangedAfterMatchedClick || (matchedClick && !string.IsNullOrWhiteSpace(headerName)))
                Log.Information("续火花打开会话标题「{Header}」与备注名「{Friend}」不同，但点击行已匹配目标，按真实昵称继续", headerName, friendName);
            if (!string.IsNullOrWhiteSpace(headerName) && !NamesEquivalent(headerName, friendName)
                && (string.IsNullOrWhiteSpace(alternateName) || !NamesEquivalent(headerName, alternateName))
                && !headerChangedAfterMatchedClick && !matchedClick)
                return (false, $"打开的聊天标题「{headerName}」与目标昵称不一致，为安全起见已跳过", false);

            // 发送前先看当前会话里今天是否已经有过聊天记录；聊过就跳过，避免重复打扰对方。
            if (await HasChatTodayAsync(session, ct))
            {
                Log.Information("续火花检测到今天已聊过，跳过发送 friend={Friend}", friendName);
                return (false, null, true);
            }
            if (!string.IsNullOrWhiteSpace(inputBox.Value<string>("text")))
            {
                // 上次发送失败（例如 Enter 未触发发送）会在输入框留下草稿，之前直接跳过导致永远失败。
                // 这里先清空残留草稿再发送；若清不掉才放弃。
                var cleared = await ClearChatInputAsync(session, ct);
                if (!cleared)
                    return (false, "聊天输入框已有草稿内容且无法自动清空，请手动清空后重试", false);
                inputBox = await WaitForChatInputAsync(session, ct, 5) ?? inputBox;
            }

            await ClickAsync(session, inputBox.Value<double?>("x") ?? 100, inputBox.Value<double?>("y") ?? 100, ct);
            await Task.Delay(300, ct);

            // 输入消息并回读校验：先用 CDP 原生 insertText 写入一次，避免 execCommand + InputEvent 重复插入导致「在干嘛？在干嘛？」
            await ClearChatInputAsync(session, ct);
            await ClickAsync(session, inputBox.Value<double?>("x") ?? 100, inputBox.Value<double?>("y") ?? 100, ct);
            await Task.Delay(250, ct);
            await PageSendAsync(session, "Input.insertText", new { text = message }, ct);
            await Task.Delay(700, ct);
            var typed = await ReadChatInputAsync(session, ct);
            if (!IsSameMessage(typed, message))
            {
                // 原生输入未成功时，清空后用页面内编辑器写入兜底一次（只调用 execCommand，不再额外派发 InputEvent）
                var cleared = await ClearChatInputAsync(session, ct);
                if (cleared)
                {
                    await EvalObjectAsync(session, @"((msg) => {
  const visible = el => { const r = el.getBoundingClientRect(); const st = getComputedStyle(el); return r.width > 100 && r.height > 20 && st.display !== 'none' && st.visibility !== 'hidden'; };
  const sels = ['[data-e2e=""msg-input""] [contenteditable=""true""]', '[class*=""chat-input-""] [contenteditable=""true""]', '[data-slate-editor=""true""][contenteditable=""true""]', '[contenteditable=""true""][role=""textbox""]', '[contenteditable=""true""]'];
  let el = null;
  for (const s of sels) { const list = Array.from(document.querySelectorAll(s)).filter(visible); if (list.length) { el = list[list.length - 1]; break; } }
  if (!el) {
    const ta = Array.from(document.querySelectorAll('textarea, input[type=""text""], input:not([type])')).filter(el => { const r = el.getBoundingClientRect(); return r.width > 120 && r.height > 24 && r.left > 300; });
    if (ta.length) el = ta[ta.length - 1];
  }
  if (!el) return { ok: false, reason: 'no-editor' };
  el.focus();
  if (typeof el.value === 'string' && (el.tagName === 'TEXTAREA' || el.tagName === 'INPUT')) {
    el.value = msg;
    el.dispatchEvent(new Event('input', { bubbles: true }));
  } else {
    try {
      const sel = window.getSelection(); const range = document.createRange();
      range.selectNodeContents(el); range.collapse(false); sel.removeAllRanges(); sel.addRange(range);
    } catch (e) {}
    document.execCommand('insertText', false, msg);
  }
  return { ok: true, text: el.innerText || el.textContent || el.value || '' };
})(" + JsString(message) + ")", ct);
                    await Task.Delay(600, ct);
                    typed = await ReadChatInputAsync(session, ct);
                }
            }
            if (!IsSameMessage(typed, message))
                return (false, $"输入文字校验不一致（编辑器内容：{typed}），已停止发送，请检查聊天页或手动重试", false);

            // Enter 发送
            await SendEnterAsync(session, ct);
            var sent = await WaitInputClearedAsync(session, ct, 9);
            if (!sent)
            {
                // 兜底：部分页面 Enter 只换行，尝试点击“发送”按钮
                var clicked = await ClickSendButtonAsync(session, ct);
                if (clicked) sent = await WaitInputClearedAsync(session, ct, 7);
            }
            if (!sent)
                return (false, "已尝试发送，但输入框未清空，无法确认消息是否送达；今天不会自动重发该好友", false);

            await Task.Delay(800, ct);
            return (true, null, false);
        }


        private async Task<bool> ClearChatInputAsync(BrowserSession session, CancellationToken ct)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                await EvalObjectAsync(session, @"(() => {
  const visible = el => { const r = el.getBoundingClientRect(); const st = getComputedStyle(el); return r.width > 100 && r.height > 20 && st.display !== 'none' && st.visibility !== 'hidden'; };
  const sels = ['[data-e2e=""msg-input""] [contenteditable=""true""]', '[class*=""chat-input-""] [contenteditable=""true""]', '[class*=""chat-input-""]', '[contenteditable=""true""][role=""textbox""]', '[data-slate-editor=""true""][contenteditable=""true""]', '.public-DraftEditor-content', '[contenteditable=""true""]'];
  let el = null;
  for (const s of sels) { const list = Array.from(document.querySelectorAll(s)).filter(visible); if (list.length) { el = list[list.length - 1]; break; } }
  if (!el) return { ok: false };
  el.focus();
  try {
    const sel = window.getSelection(); const range = document.createRange();
    range.selectNodeContents(el); sel.removeAllRanges(); sel.addRange(range);
  } catch (e) {}
  document.execCommand('delete', false, null);
  el.dispatchEvent(new InputEvent('input', { bubbles: true, cancelable: true, inputType: 'deleteContentBackward' }));
  if ((el.innerText || el.textContent || '').trim()) {
    el.innerHTML = '';
    el.dispatchEvent(new InputEvent('input', { bubbles: true, cancelable: true, inputType: 'deleteContentBackward' }));
  }
  return { ok: true, text: el.innerText || el.textContent || '' };
})()", ct);
                await Task.Delay(400, ct);
                var left = await ReadChatInputAsync(session, ct);
                if (string.IsNullOrWhiteSpace(left)) return true;
                // 兜底：按全选 + 退格
                await PageSendAsync(session, "Input.dispatchKeyEvent", new { type = "keyDown", key = "a", code = "KeyA", modifiers = 2, windowsVirtualKeyCode = 65 }, ct);
                await PageSendAsync(session, "Input.dispatchKeyEvent", new { type = "keyUp", key = "a", code = "KeyA", modifiers = 2, windowsVirtualKeyCode = 65 }, ct);
                await PageSendAsync(session, "Input.dispatchKeyEvent", new { type = "keyDown", key = "Backspace", code = "Backspace", windowsVirtualKeyCode = 8 }, ct);
                await PageSendAsync(session, "Input.dispatchKeyEvent", new { type = "keyUp", key = "Backspace", code = "Backspace", windowsVirtualKeyCode = 8 }, ct);
                await Task.Delay(400, ct);
                left = await ReadChatInputAsync(session, ct);
                if (string.IsNullOrWhiteSpace(left)) return true;
            }
            return false;
        }

        /// <summary>
        /// 检查当前打开会话的聊天记录里今天是否已经有消息（自己或对方发的都算）。只扫描右侧聊天面板内的时间分隔标签，
        /// 避免把左侧会话列表的时间或消息正文里的“今天”误判成今天聊过；判断失败时返回 false 不影响发送。
        /// </summary>
        private async Task<bool> HasChatTodayAsync(BrowserSession session, CancellationToken ct)
        {
            try
            {
                var res = await EvalObjectAsync(session, @"(() => {
  const norm = s => (s || '').replace(/\u00a0/g, ' ').replace(/\s+/g, ' ').trim();
  const visible = el => { if (!el) return false; const r = el.getBoundingClientRect(); const st = getComputedStyle(el); return r.width > 0 && r.height > 0 && st.display !== 'none' && st.visibility !== 'hidden'; };
  const inputSels = ['[data-e2e=""msg-input""] [contenteditable=""true""]', '[class*=""chat-input-""][contenteditable=""true""]', '[class*=""chat-input-""] [contenteditable=""true""]', '[contenteditable=""true""][role=""textbox""]', '[data-slate-editor=""true""][contenteditable=""true""]', 'textarea'];
  let input = null;
  for (const sel of inputSels) {
    const list = Array.from(document.querySelectorAll(sel)).filter(el => {
      if (!visible(el)) return false;
      const r = el.getBoundingClientRect();
      if (r.width < 100 || r.height < 20) return false;
      if (el.tagName === 'TEXTAREA') { const ph = (el.placeholder || '') + ' ' + (el.getAttribute('aria-label') || ''); if (/搜索|search/i.test(ph)) return false; }
      return r.left > 250 || r.top > 200;
    });
    if (list.length) { input = list[list.length - 1]; break; }
  }
  if (!input) return { today: false, diag: 'no-input' };
  const ir = input.getBoundingClientRect();
  // 从输入框向上找右侧聊天面板：取不包含整个左侧会话列表、又能覆盖消息区的最大祖先。
  let root = null, p = input.parentElement;
  for (let i = 0; i < 10 && p && p !== document.body; i++, p = p.parentElement) {
    if (!visible(p)) continue;
    const r = p.getBoundingClientRect();
    if (r.width < 240 || r.height < 160) continue;
    if (r.width > window.innerWidth * 0.94 || r.height > window.innerHeight * 0.96) break;
    root = p;
  }
  if (!root) return { today: false, diag: 'no-root' };
  const now = new Date();
  const y = now.getFullYear(), m = now.getMonth() + 1, d = now.getDate();
  const pad = n => String(n).padStart(2, '0');
  const ymd = [`${y}-${pad(m)}-${pad(d)}`, `${y}/${pad(m)}/${pad(d)}`, `${y}年${m}月${d}日`];
  const md = [`${m}月${d}日`, `${pad(m)}-${pad(d)}`];
  const tokens = [];
  const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
  let node;
  while (node = walker.nextNode()) {
    const t = norm(node.nodeValue || '');
    if (!t || t.length > 32) continue;
    const el = node.parentElement;
    if (!el || !visible(el)) continue;
    const r = el.getBoundingClientRect();
    // 只保留右侧聊天面板区域内的文字，避开左侧会话列表
    if (r.right < ir.left - 60 || r.left > Math.max(ir.right + 80, window.innerWidth)) continue;
    if (r.left < window.innerWidth * 0.22 && window.innerWidth > 700) continue;
    tokens.push(t);
  }
  for (const t of tokens) {
    if (t === '今天' || /^今天\s*\d{1,2}:\d{2}$/.test(t)) return { today: true, diag: t };
    if (ymd.some(x => t === x || t.startsWith(x + ' ') || t.startsWith(x + '　'))) return { today: true, diag: t };
    // 聊天记录里当天消息的时间分隔通常只显示 HH:mm
    if (/^([01]?\d|2[0-3]):[0-5]\d$/.test(t)) return { today: true, diag: t };
    if (md.some(x => t === x || t.startsWith(x + ' '))) return { today: true, diag: t };
  }
  return { today: false, diag: tokens.slice(-12).join(' | ').slice(0, 220) };
})()", ct);
                if (res != null && res.Value<bool?>("today") == true)
                {
                    Log.Information("续火花检查聊天记录发现今天已有消息：{Token}", res.Value<string>("diag"));
                    return true;
                }
                Log.Debug("续火花检查聊天记录今日无消息：{Diag}", res?.Value<string>("diag"));
            }
            catch (CdpException ex) { Log.Debug(ex, "检查续火花聊天记录失败，继续正常发送"); }
            catch (TimeoutException ex) { Log.Debug(ex, "检查续火花聊天记录超时，继续正常发送"); }
            catch (Exception ex) { Log.Debug(ex, "检查续火花聊天记录异常，继续正常发送"); }
            return false;
        }

        private async Task<string> ReadChatHeaderAsync(BrowserSession session, CancellationToken ct)
        {
            var text = await EvalStringAsync(session, @"(() => {
  const visible = el => { const r = el.getBoundingClientRect(); return r.width > 0 && r.height > 0; };
  const saasTitles = Array.from(document.querySelectorAll('.RightPanelHeadertitle, .StackLayoutStackChatHeadertitle')).filter(visible);
  if (saasTitles.length >= 1) return (saasTitles[saasTitles.length - 1].innerText || saasTitles[saasTitles.length - 1].textContent || '').trim().split('\n')[0].trim();
  const headers = Array.from(document.querySelectorAll('div[class*=""box-header-""]')).filter(n => visible(n)
    && Array.from(n.classList).some(c => c.startsWith('box-header-') && !c.startsWith('box-header-tail-'))
    && !Array.from(n.classList).some(c => c.startsWith('box-header-tail-')));
  if (headers.length === 1) {
    const strong = Array.from(headers[0].querySelectorAll('strong[class*=""box-header-""]')).filter(visible);
    if (strong.length === 1) return (strong[0].innerText || strong[0].textContent || '').trim().split('\n')[0].trim();
    const clone = headers[0].cloneNode(true);
    clone.querySelectorAll('[class*=""box-header-tail-""]').forEach(n => n.remove());
    return (clone.innerText || clone.textContent || '').trim().split('\n')[0].trim();
  }
  return '';
})()", ct);
            return (text ?? string.Empty).Trim();
        }

        private async Task<JObject> WaitForChatInputAsync(BrowserSession session, CancellationToken ct, int timeoutSeconds)
        {
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTime.UtcNow < deadline)
            {
                var box = await EvalObjectAsync(session, @"(() => {
  const sels = [
    '[data-e2e=""msg-input""] [contenteditable=""true""]',
    '[class*=""chat-input-""][contenteditable=""true""]',
    '[class*=""chat-input-""] [contenteditable=""true""]',
    '[contenteditable=""true""][role=""textbox""]',
    '[data-slate-editor=""true""][contenteditable=""true""]',
    '[data-slate-editor=""true""]',
    '.public-DraftEditor-content',
    '[contenteditable=""true""]'
  ];
  for (const s of sels) {
    const list = Array.from(document.querySelectorAll(s)).filter(el => {
      const r = el.getBoundingClientRect();
      return r.width > 0 && r.height > 0;
    });
    if (list.length >= 1) {
      const el = list[list.length - 1];
      el.scrollIntoView({ block: 'center', behavior: 'instant' });
      const r = el.getBoundingClientRect();
      return { found: true, x: r.left + r.width / 2, y: r.top + r.height / 2, text: (el.innerText || el.textContent || '').trim().slice(0, 200) };
    }
  }
  // 新版私信面板可能改用 textarea / 普通输入框
  const extras = Array.from(document.querySelectorAll('textarea, input[type=""text""], input:not([type]), [role=""textbox""]')).filter(el => {
    const r = el.getBoundingClientRect(); const st = getComputedStyle(el);
    if (r.width < 120 || r.height < 24 || st.display === 'none' || st.visibility === 'hidden') return false;
    const ph = (el.placeholder || '') + ' ' + (el.getAttribute('aria-label') || '');
    if (/搜索|search/i.test(ph) || el.type === 'search') return false;
    return r.left > 300 || r.top > 250;
  });
  if (extras.length >= 1) {
    const el = extras[extras.length - 1];
    el.scrollIntoView({ block: 'center', behavior: 'instant' });
    const r = el.getBoundingClientRect();
    return { found: true, x: r.left + r.width / 2, y: r.top + r.height / 2, text: String(el.value || el.innerText || el.textContent || '').trim().slice(0, 200) };
  }
  return { found: false };
})()", ct);
                if (box != null && box.Value<bool?>("found") == true) return box;
                // 点「私信」后聊天可能开在新标签页/新窗口，且初始 URL 可能是 about:blank；
                // 这里轮询所有其它 page target，谁出现了输入框就切过去。
                var other = await TryFindChatInputInOtherTargetsAsync(session, ct);
                if (other != null) return other;
                await Task.Delay(400, ct);
            }
            return null;
        }

        private async Task<JObject> TryFindChatInputInOtherTargetsAsync(BrowserSession session, CancellationToken ct)
        {
            try
            {
                var targets = await session.Cdp.SendAsync("Target.getTargets", cancellationToken: ct);
                var list = targets.Value<JArray>("targetInfos") ?? new JArray();
                foreach (var t in list)
                {
                    if (!string.Equals(t.Value<string>("type"), "page", StringComparison.OrdinalIgnoreCase)) continue;
                    var id = t.Value<string>("targetId") ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(id) || string.Equals(id, session.TargetId, StringComparison.Ordinal)) continue;
                    try
                    {
                        var attached = await session.Cdp.SendAsync("Target.attachToTarget", new { targetId = id, flatten = true }, cancellationToken: ct);
                        var sid = attached.Value<string>("sessionId");
                        if (string.IsNullOrWhiteSpace(sid)) continue;
                        try { await session.Cdp.SendAsync("Runtime.enable", null, sid, 3000, ct); } catch { }
                        var eval = await session.Cdp.SendAsync("Runtime.evaluate", new { expression = ChatInputProbeJs, awaitPromise = false, returnByValue = true }, sid, 3000, ct);
                        var val = eval["result"]?["value"] as JObject;
                        if (val != null && val.Value<bool?>("found") == true)
                        {
                            // 找到输入框，切换会话到该标签页
                            session.TargetId = id;
                            session.PageSessionId = sid;
                            try { await PageSendAsync(session, "Page.enable", null, ct); } catch { }
                            try { await PageSendAsync(session, "Emulation.setDeviceMetricsOverride", new { width = ViewportWidth, height = ViewportHeight, deviceScaleFactor = 1, mobile = false }, ct); } catch { }
                            Log.Information("续火花在新标签页中找到了聊天输入框 targetId={TargetId}", id);
                            return val;
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }

        private const string ChatInputProbeJs = @"(() => {
  const visible = el => { const r = el.getBoundingClientRect(); const st = getComputedStyle(el); return r.width > 0 && r.height > 0 && st.display !== 'none' && st.visibility !== 'hidden'; };
  const roots = [document];
  for (let i = 0; i < roots.length && i < 10; i++) {
    try { roots[i].querySelectorAll('iframe').forEach(f => { try { const d = f.contentDocument; if (d) roots.push(d); } catch (e) {} }); } catch (e) {}
  }
  const sels = [
    '[data-e2e=""msg-input""] [contenteditable=""true""]',
    '[class*=""chat-input-""][contenteditable=""true""]',
    '[class*=""chat-input-""] [contenteditable=""true""]',
    '[contenteditable=""true""][role=""textbox""]',
    '[data-slate-editor=""true""][contenteditable=""true""]',
    '[data-slate-editor=""true""]',
    '.public-DraftEditor-content',
    '[contenteditable=""true""]'
  ];
  for (const doc of roots) {
    for (const s of sels) {
      const list = Array.from(doc.querySelectorAll(s)).filter(visible);
      if (list.length >= 1) {
        const el = list[list.length - 1];
        try { el.scrollIntoView({ block: 'center', behavior: 'instant' }); } catch (e) {}
        const r = el.getBoundingClientRect();
        return { found: true, x: r.left + r.width / 2, y: r.top + r.height / 2, text: (el.innerText || el.textContent || '').trim().slice(0, 200) };
      }
    }
    const extras = Array.from(doc.querySelectorAll('textarea, input[type=""text""], input:not([type]), [role=""textbox""]')).filter(el => {
      const r = el.getBoundingClientRect(); const st = getComputedStyle(el);
      if (r.width < 120 || r.height < 24 || st.display === 'none' || st.visibility === 'hidden') return false;
      const ph = (el.placeholder || '') + ' ' + (el.getAttribute('aria-label') || '');
      if (/搜索|search/i.test(ph) || el.type === 'search') return false;
      return r.left > 300 || r.top > 250;
    });
    if (extras.length >= 1) {
      const el = extras[extras.length - 1];
      try { el.scrollIntoView({ block: 'center', behavior: 'instant' }); } catch (e) {}
      const r = el.getBoundingClientRect();
      return { found: true, x: r.left + r.width / 2, y: r.top + r.height / 2, text: String(el.value || el.innerText || el.textContent || '').trim().slice(0, 200) };
    }
  }
  return { found: false };
})()";

        private async Task<string> ReadChatInputAsync(BrowserSession session, CancellationToken ct)
        {
            var text = await EvalStringAsync(session, @"(() => {
  const sels = [
    '[data-e2e=""msg-input""] [contenteditable=""true""]',
    '[class*=""chat-input-""][contenteditable=""true""]',
    '[class*=""chat-input-""] [contenteditable=""true""]',
    '[contenteditable=""true""][role=""textbox""]',
    '[data-slate-editor=""true""][contenteditable=""true""]',
    '[data-slate-editor=""true""]',
    '.public-DraftEditor-content',
    '[contenteditable=""true""]'
  ];
  for (const s of sels) {
    const list = Array.from(document.querySelectorAll(s)).filter(el => { const r = el.getBoundingClientRect(); return r.width > 0 && r.height > 0; });
    if (list.length >= 1) return (list[list.length - 1].innerText || list[list.length - 1].textContent || list[list.length - 1].value || '');
  }
  const extras = Array.from(document.querySelectorAll('textarea, input[type=""text""], input:not([type]), [role=""textbox""]')).filter(el => {
    const r = el.getBoundingClientRect(); const st = getComputedStyle(el);
    if (r.width < 120 || r.height < 24 || st.display === 'none' || st.visibility === 'hidden') return false;
    const ph = (el.placeholder || '') + ' ' + (el.getAttribute('aria-label') || '');
    if (/搜索|search/i.test(ph) || el.type === 'search') return false;
    return r.left > 300 || r.top > 250;
  });
  if (extras.length >= 1) return String(extras[extras.length - 1].value || '');
  return '';
})()", ct);
            return NormalizeMessage(text);
        }

        private static bool IsSameMessage(string actual, string expected)
        {
            return NormalizeMessage(actual) == NormalizeMessage(expected);
        }

        private static string NormalizeMessage(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            var text = value.Replace("\r\n", "\n").Replace('\r', '\n').Replace('\u00a0', ' ');
            // Slate/contenteditable 常带零宽字符（\u200B 等）或多余空白，回读时肉眼一致但字符串不相等，必须清理后再比对
            text = Regex.Replace(text, @"[\u200B-\u200D\uFEFF]", string.Empty);
            text = Regex.Replace(text, @"\s+", " ").Trim();
            return text;
        }

        private async Task<bool> WaitInputClearedAsync(BrowserSession session, CancellationToken ct, int timeoutSeconds)
        {
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTime.UtcNow < deadline)
            {
                var text = await ReadChatInputAsync(session, ct);
                if (string.IsNullOrWhiteSpace(text)) return true;
                await Task.Delay(400, ct);
            }
            return false;
        }

        private async Task SendEnterAsync(BrowserSession session, CancellationToken ct)
        {
            await PageSendAsync(session, "Input.dispatchKeyEvent", new
            {
                type = "keyDown", key = "Enter", code = "Enter",
                windowsVirtualKeyCode = 13, nativeVirtualKeyCode = 13, text = "\r"
            }, ct);
            await PageSendAsync(session, "Input.dispatchKeyEvent", new
            {
                type = "keyUp", key = "Enter", code = "Enter",
                windowsVirtualKeyCode = 13, nativeVirtualKeyCode = 13
            }, ct);
        }

        private async Task<bool> ClickSendButtonAsync(BrowserSession session, CancellationToken ct)
        {
            var btn = await EvalObjectAsync(session, @"(() => {
  const nodes = Array.from(document.querySelectorAll('button, [role=""button""], [class*=""send""]'));
  for (const n of nodes) {
    const r = n.getBoundingClientRect();
    if (r.width <= 0 || r.height <= 0) continue;
    const txt = (n.innerText || n.textContent || '').trim();
    const cls = String(n.className || '');
    if (txt === '发送' || /send/i.test(cls) && !/disabled/i.test(cls)) {
      return { found: true, x: r.left + r.width / 2, y: r.top + r.height / 2 };
    }
  }
  return { found: false };
})()", ct);
            if (btn == null || btn.Value<bool?>("found") != true) return false;
            await ClickAsync(session, btn.Value<double?>("x") ?? 100, btn.Value<double?>("y") ?? 100, ct);
            return true;
        }

        private async Task ClickAsync(BrowserSession session, double x, double y, CancellationToken ct)
        {
            await PageSendAsync(session, "Input.dispatchMouseEvent", new
            {
                type = "mouseMoved", x, y, button = "none", buttons = 0
            }, ct);
            await PageSendAsync(session, "Input.dispatchMouseEvent", new
            {
                type = "mousePressed", x, y, button = "left", buttons = 1, clickCount = 1
            }, ct);
            await PageSendAsync(session, "Input.dispatchMouseEvent", new
            {
                type = "mouseReleased", x, y, button = "left", buttons = 0, clickCount = 1
            }, ct);
        }

        private static string NormalizeName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return string.Empty;
            return Regex.Replace(name.Replace("\u00a0", " ").Trim(), @"\s+", " ");
        }

        private static string NormalizeLooseName(string name)
        {
            var normalized = NormalizeName(name);
            if (string.IsNullOrEmpty(normalized)) return string.Empty;
            return Regex.Replace(normalized, @"[\s\.。·•~～!！]+$", string.Empty);
        }

        private static bool NamesEquivalent(string a, string b)
        {
            var na = NormalizeName(a);
            var nb = NormalizeName(b);
            if (string.IsNullOrEmpty(na) || string.IsNullOrEmpty(nb)) return false;
            if (na == nb) return true;
            var la = NormalizeLooseName(na);
            var lb = NormalizeLooseName(nb);
            return !string.IsNullOrEmpty(la) && la == lb;
        }

        private static string JsString(string value)
        {
            var sb = new StringBuilder("\"");
            foreach (var c in value ?? string.Empty)
            {
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\u2028': sb.Append("\\u2028"); break;
                    case '\u2029': sb.Append("\\u2029"); break;
                    default:
                        if (c < 32) sb.Append("\\u" + ((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        private static string SafeDiagUrl(string href)
        {
            if (string.IsNullOrWhiteSpace(href)) return "(空)";
            return href.Length > 120 ? href.Substring(0, 120) : href;
        }

        private static string ShortDiag(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "(空白)";
            var oneLine = Regex.Replace(text, @"\s+", " ").Trim();
            return oneLine.Length > 120 ? oneLine.Substring(0, 120) + "…" : oneLine;
        }

        private Task<JObject> PageSendAsync(BrowserSession session, string method, object parameters, CancellationToken ct)
        {
            return session.Cdp.SendAsync(method, parameters, session.PageSessionId, 20000, ct);
        }

        private async Task<JToken> EvalTokenAsync(BrowserSession session, string expression, CancellationToken ct)
        {
            try
            {
                var result = await PageSendAsync(session, "Runtime.evaluate",
                    new { expression, awaitPromise = false, returnByValue = true }, ct);
                if (result["exceptionDetails"] != null) return null;
                return result["result"]?["value"];
            }
            catch (Exception ex) when (ex is CdpException || ex is TimeoutException)
            {
                return null;
            }
        }

        private async Task<JObject> EvalObjectAsync(BrowserSession session, string expression, CancellationToken ct)
        {
            var token = await EvalTokenAsync(session, expression, ct);
            return token as JObject;
        }

        private async Task<string> EvalStringAsync(BrowserSession session, string expression, CancellationToken ct)
        {
            var token = await EvalTokenAsync(session, expression, ct);
            return token != null && token.Type == JTokenType.String ? token.Value<string>() : null;
        }
    }
}

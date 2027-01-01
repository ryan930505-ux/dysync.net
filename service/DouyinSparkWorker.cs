using dy.net.model.entity;
using Microsoft.Extensions.Hosting;
using SqlSugar;

namespace dy.net.service
{
    /// <summary>
    /// 每天在配置的时间窗口内自动执行一次续火花。执行时间由 AppConfig 的 LastRunDate 约束，
    /// 发送失败也不会当天自动重试，避免不确定是否送达时重复发消息。
    /// </summary>
    public class DouyinSparkWorker : BackgroundService
    {
        private readonly IServiceScopeFactory _scopes;
        private readonly DouyinSparkService _sparkService;

        public DouyinSparkWorker(IServiceScopeFactory scopes, DouyinSparkService sparkService)
        {
            _scopes = scopes;
            _sparkService = sparkService;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = _scopes.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
                    var configs = await db.Queryable<DouyinSparkConfig>().Where(x => x.Enabled).ToListAsync();
                    var now = DateTime.Now;
                    var today = DouyinSparkService.Today;
                    var time = now.TimeOfDay;
                    foreach (var cfg in configs)
                    {
                        if (cfg.LastRunDate == today) continue;
                        if (!InWindow(cfg.StartTime, cfg.EndTime, time)) continue;
                        var hasTargets = await db.Queryable<DouyinSparkTarget>()
                            .Where(x => x.CookieId == cfg.Id && x.Enabled && (x.LastSentDate == null || x.LastSentDate != today))
                            .AnyAsync();
                        if (!hasTargets) continue;
                        var (started, _) = await _sparkService.TryStartRunAsync(cfg.Id, null, false);
                        if (started) break; // 串行启动，下个循环再处理其他账号
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    Serilog.Log.Error(ex, "自动续火花调度循环失败");
                }
                try { await Task.Delay(20000, stoppingToken); }
                catch (OperationCanceledException) { break; }
            }
        }

        public static bool InWindow(string start, string end, TimeSpan now)
        {
            if (!TryParseTime(start, out var s) || !TryParseTime(end, out var e)) return false;
            if (s <= e) return now >= s && now <= e;
            // 跨午夜时间窗口，例如 22:00 - 02:00
            return now >= s || now <= e;
        }

        private static bool TryParseTime(string text, out TimeSpan time)
        {
            time = default;
            if (string.IsNullOrWhiteSpace(text)) return false;
            return TimeSpan.TryParseExact(text.Trim(), @"hh\:mm", System.Globalization.CultureInfo.InvariantCulture, out time);
        }
    }
}

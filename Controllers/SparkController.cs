using dy.net.model.dto;
using dy.net.service;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace dy.net.Controllers
{
    [Authorize]
    [ApiController]
    [Route("api/spark")]
    public class SparkController : ControllerBase
    {
        private readonly DouyinSparkService _service;
        public SparkController(DouyinSparkService service) { _service = service; }

        public class ConfigRequest : SparkConfigDto { }
        public class CookieRequest { public string CookieId { get; set; } }
        public class AddTargetRequest { public string CookieId { get; set; } public string FriendName { get; set; } }
        public class TargetIdRequest { public string Id { get; set; } }
        public class TargetEnabledRequest { public string Id { get; set; } public bool Enabled { get; set; } }
        public class RunRequest { public string CookieId { get; set; } public string TargetId { get; set; } }

        [HttpGet("accounts")]
        public async Task<IActionResult> Accounts() => ApiResult.Success(await _service.GetAccountsAsync());

        [HttpGet("config")]
        public async Task<IActionResult> GetConfig(string cookieId)
        {
            if (string.IsNullOrWhiteSpace(cookieId)) return ApiResult.Fail("请先选择抖音账号");
            return ApiResult.Success(await _service.GetConfigAsync(cookieId));
        }

        [HttpPost("config")]
        public async Task<IActionResult> SaveConfig([FromBody] ConfigRequest request)
        {
            try { return ApiResult.Success(await _service.SaveConfigAsync(request?.Id, request)); }
            catch (ArgumentException ex) { return ApiResult.Fail(ex.Message); }
        }

        [HttpGet("targets")]
        public async Task<IActionResult> Targets(string cookieId)
        {
            if (string.IsNullOrWhiteSpace(cookieId)) return ApiResult.Success(new List<SparkTargetDto>());
            return ApiResult.Success(await _service.GetTargetsAsync(cookieId));
        }

        [HttpGet("success-logs")]
        public async Task<IActionResult> SuccessLogs(string cookieId, int limit = 50)
        {
            if (string.IsNullOrWhiteSpace(cookieId)) return ApiResult.Success(new List<SparkSuccessLogDto>());
            return ApiResult.Success(await _service.GetSuccessLogsAsync(cookieId, limit));
        }

        /// <summary>查找互关好友（支持按昵称/抖音号过滤）；refresh=true 时忽略缓存重新拉取。</summary>
        [HttpGet("mutual-friends")]
        public async Task<IActionResult> MutualFriends(string cookieId, string keyword = null, bool refresh = false)
        {
            try { return ApiResult.Success(await _service.GetMutualFriendsAsync(cookieId, keyword, refresh, HttpContext.RequestAborted)); }
            catch (ArgumentException ex) { return ApiResult.Fail(ex.Message); }
            catch (Exception ex) { return ApiResult.Fail("查找互关好友失败：" + ex.Message); }
        }

        [HttpPost("targets/add")]
        public async Task<IActionResult> AddTarget(AddTargetRequest request)
        {
            try { return ApiResult.Success(await _service.AddTargetAsync(request?.CookieId, request?.FriendName)); }
            catch (ArgumentException ex) { return ApiResult.Fail(ex.Message); }
        }

        [HttpPost("targets/enable")]
        public async Task<IActionResult> EnableTarget(TargetEnabledRequest request)
        {
            try { await _service.UpdateTargetEnabledAsync(request?.Id, request?.Enabled ?? false); return ApiResult.Success(); }
            catch (ArgumentException ex) { return ApiResult.Fail(ex.Message); }
        }

        [HttpPost("targets/delete")]
        public async Task<IActionResult> DeleteTarget(TargetIdRequest request)
        {
            try { await _service.DeleteTargetAsync(request?.Id); return ApiResult.Success(); }
            catch (ArgumentException ex) { return ApiResult.Fail(ex.Message); }
        }

        [HttpPost("targets/reset")]
        public async Task<IActionResult> ResetTarget(TargetIdRequest request)
        {
            try { await _service.ResetTargetAsync(request?.Id); return ApiResult.Success(); }
            catch (ArgumentException ex) { return ApiResult.Fail(ex.Message); }
        }

        /// <summary>立即执行一轮（批量发送今天未发送的启用好友）；传 targetId 时只发该好友。</summary>
        [HttpPost("run")]
        public async Task<IActionResult> Run(RunRequest request)
        {
            var singleTarget = !string.IsNullOrWhiteSpace(request?.TargetId);
            var (started, error) = await _service.TryStartRunAsync(request?.CookieId, request?.TargetId, singleForce: singleTarget);
            if (!started) return ApiResult.Fail(error ?? "无法启动发送");
            return ApiResult.Success(new { message = singleTarget ? "已开始发送，请稍后刷新查看结果" : "已开始本轮续火花，请稍后刷新查看结果" });
        }
    }
}

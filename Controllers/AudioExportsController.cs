using dy.net.model.dto;
using dy.net.model.entity;
using dy.net.service;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSugar;
using dy.net.utils;
using System.IO.Compression;

namespace dy.net.Controllers;

[Authorize]
[ApiController]
[Route("api/audio-exports")]
public class AudioExportsController : ControllerBase
{
    private static readonly SemaphoreSlim CreateGate = AudioExportQueue.CreateGate;
    private readonly ISqlSugarClient db;
    private readonly AudioExportWorker worker;
    public AudioExportsController(ISqlSugarClient db, AudioExportWorker worker) { this.db = db; this.worker = worker; }
    public class CreateRequest
    {
        public string VideoId { get; set; }
        public string ExportId { get; set; }
        public string Format { get; set; }
        public string FileName { get; set; }
        public bool Overwrite { get; set; }
    }

    public class BatchRequest
    {
        public List<string> Ids { get; set; }
    }

    [HttpPost]
    public async Task<IActionResult> Create(CreateRequest request)
    {
        var format = request.Format?.Trim().ToLowerInvariant();
        if (format != "m4a" && format != "mp3") return ApiResult.Fail("请选择 M4A 或 MP3 格式");
        if (string.IsNullOrWhiteSpace(request.VideoId)) return ApiResult.Fail("请选择视频");
        var video = await db.Queryable<DouyinVideo>().InSingleAsync(request.VideoId);
        if (video == null) return ApiResult.Fail("本地视频不存在，请先完成同步");

        string videoPath;
        try
        {
            videoPath = UserPathGuard.ValidateFile(video.VideoSavePath, "视频保存路径");
        }
        catch (UserPathException ex)
        {
            return ApiResult.Fail(ex.Message);
        }

        if (!System.IO.File.Exists(videoPath)) return ApiResult.Fail("本地视频不存在，请先完成同步");
        await CreateGate.WaitAsync();
        try
        {
            var existing = await db.Queryable<AudioExport>().Where(x => x.VideoId == video.Id).ToListAsync();
            if (existing.Any(x => x.Status == "queued" || x.Status == "processing"))
                return ApiResult.Fail("该视频已有任务排队或处理中，请完成后再导出");
            if (existing.Count > 0 && !request.Overwrite)
                return ApiResult.Fail("该视频已有导出记录，请确认重新导出后再提交");

            var previous = !string.IsNullOrWhiteSpace(request.ExportId)
                ? existing.FirstOrDefault(x => x.Id == request.ExportId)
                : existing.Where(x => x.Format == format).OrderByDescending(x => x.CreatedAt).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(request.ExportId) && previous == null)
                return ApiResult.Fail("原导出记录不存在，请刷新列表后重试");

            var task = new AudioExport
            {
                Id = previous?.Id ?? Guid.NewGuid().ToString("N"), VideoId = video.Id, VideoTitle = video.VideoTitle, Author = video.Author,
                PreviousOutputPath = previous == null ? null : previous.PreviousOutputPath ?? worker.GetOutputPath(previous),
                Format = format, FileName = AudioExportFileName.Create(request.FileName, videoPath, video.VideoTitle, format), Status = "queued", CreatedAt = DateTime.Now
            };
            var config = worker.IsFpk ? await db.Queryable<AppConfig>().FirstAsync() : null;
            var cookie = worker.IsFpk && !string.IsNullOrWhiteSpace(video.CookieId)
                ? await db.Queryable<DouyinCookie>().InSingleAsync(video.CookieId) : null;
            try { task.OutputPath = worker.ResolveOutputPath(task, cookie?.AudioExportPath ?? config?.AudioExportPath); }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is NotSupportedException)
            { return ApiResult.Fail(ex.Message); }
            if (previous == null) await db.Insertable(task).ExecuteCommandAsync();
            else await db.Updateable(task).ExecuteCommandAsync();
            return ApiResult.Success(task);
        }
        finally { CreateGate.Release(); }
    }

    [HttpGet]
    public async Task<IActionResult> List(int page = 1, int pageSize = 10, string author = null, string title = null, string status = null, string format = null)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        RefAsync<int> total = 0;
        var query = db.Queryable<AudioExport>();
        if (!string.IsNullOrWhiteSpace(author))
        {
            author = author.Trim();
            query = query.Where(x => x.Author.Contains(author) || SqlFunc.Subqueryable<DouyinVideo>().Where(v => v.Id == x.VideoId && v.Author.Contains(author)).Any());
        }
        if (!string.IsNullOrWhiteSpace(title)) query = query.Where(x => x.VideoTitle.Contains(title.Trim()));
        if (!string.IsNullOrWhiteSpace(status)) query = query.Where(x => x.Status == status);
        if (!string.IsNullOrWhiteSpace(format)) query = query.Where(x => x.Format == format);
        var records = await query.OrderByDescending(x => x.CreatedAt)
            .OrderByDescending(x => x.Id).ToPageListAsync(page, pageSize, total);
        var ids = records.Select(x => x.VideoId).Distinct().ToList();
        if (ids.Count > 0)
        {
            var videos = await db.Queryable<DouyinVideo>().Where(x => ids.Contains(x.Id)).ToListAsync();
            foreach (var record in records)
                record.Author ??= videos.FirstOrDefault(x => x.Id == record.VideoId)?.Author;
        }
        return ApiResult.Success(new { records, total = total.Value });
    }

    [HttpPost("batch/reexport")]
    public async Task<IActionResult> BatchReExport([FromBody] BatchRequest request)
    {
        var ids = request?.Ids?.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct().ToList() ?? new List<string>();
        if (ids.Count == 0) return ApiResult.Fail("请选择要重新导出的音频");
        await CreateGate.WaitAsync();
        try
        {
            var tasks = await db.Queryable<AudioExport>().Where(x => ids.Contains(x.Id)).ToListAsync();
            var config = worker.IsFpk ? await db.Queryable<AppConfig>().FirstAsync() : null;
            var activeVideoIds = (await db.Queryable<AudioExport>()
                .Where(x => x.Status == "queued" || x.Status == "processing")
                .Select(x => x.VideoId).ToListAsync()).ToHashSet(StringComparer.Ordinal);
            int queued = 0, skipped = 0, failed = 0;
            foreach (var task in tasks)
            {
                if (task.Status == "queued" || task.Status == "processing") { skipped++; continue; }
                if (activeVideoIds.Contains(task.VideoId)) { skipped++; continue; }
                try
                {
                    var video = await db.Queryable<DouyinVideo>().InSingleAsync(task.VideoId);
                    if (video == null) { failed++; continue; }
                    var videoPath = UserPathGuard.ValidateFile(video.VideoSavePath, "视频保存路径");
                    if (!System.IO.File.Exists(videoPath)) { failed++; continue; }
                    var oldOutput = worker.GetOutputPath(task);
                    task.PreviousOutputPath = !string.IsNullOrWhiteSpace(task.PreviousOutputPath) ? task.PreviousOutputPath : oldOutput;
                    task.VideoTitle = video.VideoTitle;
                    task.Author = video.Author;
                    task.FileName = AudioExportFileName.Create(task.FileName, videoPath, video.VideoTitle, task.Format);
                    task.Status = "queued";
                    task.CreatedAt = DateTime.Now;
                    task.CompletedAt = null;
                    task.Error = null;
                    task.FileSize = 0;
                    var cookie = worker.IsFpk && !string.IsNullOrWhiteSpace(video.CookieId)
                        ? await db.Queryable<DouyinCookie>().InSingleAsync(video.CookieId) : null;
                    task.OutputPath = worker.ResolveOutputPath(task, cookie?.AudioExportPath ?? config?.AudioExportPath);
                    await db.Updateable(task).ExecuteCommandAsync();
                    queued++;
                }
                catch (Exception ex) when (ex is UserPathException || ex is ArgumentException || ex is InvalidOperationException || ex is NotSupportedException)
                {
                    Serilog.Log.Warning(ex, "批量重新导出音频失败 {TaskId}", task.Id);
                    failed++;
                }
            }
            var message = queued > 0 ? $"已重新加入导出队列 {queued} 条" : "没有可重新导出的音频记录";
            if (skipped > 0) message += $"，跳过 {skipped} 条排队中/处理中的任务";
            if (failed > 0) message += $"，{failed} 条因视频不存在或路径无效未加入";
            return ApiResult.Success(new { queued, skipped, failed }, message);
        }
        finally { CreateGate.Release(); }
    }

    [HttpPost("batch/delete")]
    public async Task<IActionResult> BatchDelete([FromBody] BatchRequest request)
    {
        var ids = request?.Ids?.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct().ToList() ?? new List<string>();
        if (ids.Count == 0) return ApiResult.Fail("请选择要删除的音频");
        var tasks = await db.Queryable<AudioExport>().Where(x => ids.Contains(x.Id)).ToListAsync();
        int deleted = 0, skipped = 0, fileFailed = 0;
        var fileErrors = new List<string>();
        foreach (var task in tasks)
        {
            if (task.Status == "queued" || task.Status == "processing") { skipped++; continue; }
            var hasFileError = false;
            foreach (var candidate in new[] { task.OutputPath, task.PreviousOutputPath }.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct())
            {
                try
                {
                    var path = UserPathGuard.ValidateFilePathForWrite(candidate, "音频导出路径");
                    if (!System.IO.File.Exists(path)) continue;
                    var shared = await db.Queryable<AudioExport>()
                        .Where(x => x.Id != task.Id && (x.OutputPath == candidate || x.PreviousOutputPath == candidate)).AnyAsync();
                    if (!shared)
                    {
                        System.IO.File.Delete(path);
                        EmptyDirectoryCleaner.PruneEmptyParents(path);
                    }
                }
                catch (Exception ex)
                {
                    hasFileError = true;
                    fileFailed++;
                    Serilog.Log.Warning(ex, "删除音频文件失败 {Path}", candidate);
                    fileErrors.Add($"{task.VideoTitle ?? task.Id}：{ex.GetBaseException().Message}");
                }
            }

            if (hasFileError)
            {
                // 文件没删掉时保留记录，避免界面提示已删除但磁盘文件仍在，也方便用户重试。
                continue;
            }

            await db.Deleteable<AudioExport>().Where(x => x.Id == task.Id).ExecuteCommandAsync();
            deleted++;
        }
        var message = deleted > 0 ? $"已删除 {deleted} 条音频导出记录及对应文件" : "没有可删除的音频导出记录";
        if (skipped > 0) message += $"，跳过 {skipped} 条排队中/处理中的任务";
        if (fileFailed > 0) message += $"，{fileFailed} 条因文件占用或权限不足未删除，记录已保留";
        return ApiResult.Success(new { deleted, skipped, fileFailed }, message);
    }

    [HttpGet("batch/download")]
    public async Task<IActionResult> BatchDownload([FromQuery] string ids)
    {
        var idList = (ids ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();
        if (idList.Count == 0) return BadRequest("请选择要下载的音频");
        var tasks = await db.Queryable<AudioExport>()
            .Where(x => idList.Contains(x.Id) && x.Status == "completed")
            .OrderBy(x => x.CreatedAt).ToListAsync();
        var files = new List<(string Path, string Name)>();
        foreach (var task in tasks)
        {
            try
            {
                var path = UserPathGuard.ValidateFile(worker.GetOutputPath(task), "音频导出路径");
                if (!System.IO.File.Exists(path)) continue;
                var name = task.FileName;
                if (string.IsNullOrWhiteSpace(name)) name = string.Concat((task.VideoTitle ?? "音频").Take(80).Select(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c) ? '_' : c)) + "." + task.Format;
                // 只保留文件名，防止历史数据中的目录分隔符在解压时形成路径穿越。
                name = Path.GetFileName(name.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar));
                if (string.IsNullOrWhiteSpace(name)) name = $"audio-{task.Id}.{task.Format}";
                files.Add((path, name));
            }
            catch (UserPathException) { }
        }
        if (files.Count == 0) return NotFound("所选音频没有可下载的文件");
        Response.ContentType = "application/zip";
        Response.Headers["Content-Disposition"] = "attachment; filename=\"audio-exports.zip\"";
        using var archive = new ZipArchive(Response.Body, ZipArchiveMode.Create, leaveOpen: true);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var entryName = file.Name;
            var stem = Path.GetFileNameWithoutExtension(entryName);
            var ext = Path.GetExtension(entryName);
            var n = 1;
            while (!used.Add(entryName)) entryName = $"{stem} ({n++}){ext}";
            var entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
            await using var output = entry.Open();
            await using var input = System.IO.File.OpenRead(file.Path);
            await input.CopyToAsync(output);
        }
        return new EmptyResult();
    }

    [HttpGet("video/{videoId}")]
    public async Task<IActionResult> History(string videoId) => ApiResult.Success(
        await db.Queryable<AudioExport>().Where(x => x.VideoId == videoId).OrderByDescending(x => x.CreatedAt).ToListAsync());

    [HttpGet("{id}/download")]
    public async Task<IActionResult> Download(string id)
    {
        var task = await db.Queryable<AudioExport>().InSingleAsync(id);
        if (task == null || task.Status != "completed") return NotFound("音频尚未导出成功");

        string path;
        try
        {
            path = UserPathGuard.ValidateFile(worker.GetOutputPath(task), "音频导出路径");
        }
        catch (UserPathException)
        {
            return NotFound("音频文件已不存在");
        }

        if (!System.IO.File.Exists(path)) return NotFound("音频文件已不存在");
        var name = string.Concat((task.VideoTitle ?? "音频").Take(100).Select(c =>
            char.IsControl(c) || "<>:\"/\\|?*".Contains(c) ? '_' : c));
        var downloadName = Path.GetFileName(task.FileName ?? string.Empty);
        if (string.IsNullOrWhiteSpace(downloadName)) downloadName = name + "." + task.Format;
        return PhysicalFile(path, task.Format == "mp3" ? "audio/mpeg" : "audio/mp4", downloadName, true);
    }
}


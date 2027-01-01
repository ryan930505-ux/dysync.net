using dy.net.model.dto;
using dy.net.model.entity;
using dy.net.utils;
using SqlSugar;

namespace dy.net.service;

public static class AudioExportQueue
{
    // Manual and automatic submissions share the same duplicate check lock.
    public static readonly SemaphoreSlim CreateGate = new(1, 1);

    public static async Task<int> EnqueueAutomaticAsync(ISqlSugarClient db, DouyinCollectCate category, IEnumerable<string> awemeIds)
    {
        if (category?.CateType != VideoTypeEnum.dy_custom_collect || !category.AutoExportAudio) return 0;
        return await EnqueueAsync(db, awemeIds);
    }

    /// <summary>抖音授权账号开启「音频导出」后，把该账号本次下载的视频加入自动导出队列。</summary>
    public static Task<int> EnqueueAutomaticForAccountAsync(ISqlSugarClient db, IEnumerable<string> awemeIds)
        => EnqueueAsync(db, awemeIds);

    private static async Task<int> EnqueueAsync(ISqlSugarClient db, IEnumerable<string> awemeIds)
    {
        var ids = (awemeIds ?? Enumerable.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (ids.Count == 0) return 0;
        await CreateGate.WaitAsync();
        try
        {
            // Resolve persisted IDs: deduplication may have reused an existing video record.
            var videos = await db.Queryable<DouyinVideo>().Where(x => ids.Contains(x.AwemeId)).ToListAsync();
            var videoIds = videos.Select(x => x.Id).ToList();
            if (videoIds.Count == 0) return 0;
            var existing = await db.Queryable<AudioExport>().Where(x => videoIds.Contains(x.VideoId)
                && (x.Status == "queued" || x.Status == "processing" || x.Status == "completed")).ToListAsync();
            var exported = existing.Select(x => x.VideoId).ToHashSet();
            var tasks = videos.Where(x => !exported.Contains(x.Id) && File.Exists(x.VideoSavePath)).Select(video => new AudioExport
            {
                Id = Guid.NewGuid().ToString("N"), VideoId = video.Id, VideoTitle = video.VideoTitle, Author = video.Author,
                Format = "m4a", FileName = AudioExportFileName.Create(null, video.VideoSavePath, video.VideoTitle, "m4a"),
                Status = "queued", CreatedAt = DateTime.Now
                // The worker resolves the normal Docker/FPK output directory when processing.
            }).ToList();
            if (tasks.Count == 0) return 0;
            var inserted = await db.Insertable(tasks).ExecuteCommandAsync();
            if (inserted != tasks.Count) throw new InvalidOperationException("自动音频导出任务入队失败");
            return inserted;
        }
        finally { CreateGate.Release(); }
    }
}

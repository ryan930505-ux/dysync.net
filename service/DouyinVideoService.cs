using ClockSnowFlake;
using dy.net.model.dto;
using dy.net.model.entity;
using dy.net.repository;
using dy.net.utils;
using Serilog;
using SqlSugar;

namespace dy.net.service
{
    public class DouyinVideoService
    {

        private readonly ISqlSugarClient sqlSugarClient;

        private readonly DouyinVideoRepository _dyCollectVideoRepository;
        private readonly DouyinCookieRepository douyinCookieRepository;
        private readonly DouyinVideoStatisticsService videoStatisticsService;
        private static readonly SemaphoreSlim VideoMutationLock = new(1, 1);

        public DouyinVideoService(
            DouyinVideoRepository dyCollectVideoRepository,
            DouyinCookieRepository douyinCookieRepository,
            ISqlSugarClient sqlSugarClient,
            DouyinVideoStatisticsService videoStatisticsService)
        {
            _dyCollectVideoRepository = dyCollectVideoRepository;
            this.douyinCookieRepository = douyinCookieRepository;
            this.sqlSugarClient = sqlSugarClient;
            this.videoStatisticsService = videoStatisticsService;
        }


        public Task<int> QueueAutomaticAudioExportsAsync(DouyinCollectCate category, IEnumerable<string> awemeIds)
            => AudioExportQueue.EnqueueAutomaticAsync(sqlSugarClient, category, awemeIds);

        public Task<int> QueueAutomaticAudioExportsForAccountAsync(IEnumerable<string> awemeIds)
            => AudioExportQueue.EnqueueAutomaticForAccountAsync(sqlSugarClient, awemeIds);

        public async Task<bool> DeleteById(string Id)
        {
            return await WithVideoMutationLockAsync(async () =>
            {
                var video = await _dyCollectVideoRepository.GetByIdAsync(Id);
                if (video == null)
                    return false;

                return await _dyCollectVideoRepository.UseTranAsync(async () =>
                {
                    if (!await _dyCollectVideoRepository.DeleteByIdAsync(Id))
                        throw new InvalidOperationException($"视频删除失败：{Id}");
                    await RemoveCategoryMembershipsAsync(new[] { Id });
                    await videoStatisticsService.ApplyChangesAsync(new[] { video }, Array.Empty<DouyinVideo>());
                }, ex => Log.Error(ex, "删除视频及更新统计失败：VideoId={VideoId}", Id));
            });
        }

        private async Task<(List<string> RecordIds, List<string> Errors)> DeleteAudioExportFilesForVideoAsync(string videoId)
        {
            var recordIds = new List<string>();
            var errors = new List<string>();
            if (string.IsNullOrWhiteSpace(videoId)) return (recordIds, errors);

            var tasks = await sqlSugarClient.Queryable<AudioExport>()
                .Where(x => x.VideoId == videoId)
                .ToListAsync();

            foreach (var task in tasks)
            {
                var taskFailed = false;
                var paths = new[] { task.OutputPath, task.PreviousOutputPath }
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => x.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                foreach (var path in paths)
                {
                    try
                    {
                        if (!File.Exists(path)) continue;

                        var sharedByOtherTask = await sqlSugarClient.Queryable<AudioExport>()
                            .Where(x => x.Id != task.Id &&
                                (x.OutputPath == path || x.PreviousOutputPath == path))
                            .AnyAsync();
                        if (sharedByOtherTask) continue;

                        var safePath = UserPathGuard.ValidateFile(path, "音频导出文件", mustExist: false);
                        File.Delete(safePath);
                        EmptyDirectoryCleaner.PruneEmptyParents(safePath);
                    }
                    catch (Exception ex)
                    {
                        taskFailed = true;
                        errors.Add($"音频文件 {path} 删除失败：{ex.Message}");
                    }
                }

                if (!taskFailed)
                    recordIds.Add(task.Id);
            }

            return (recordIds, errors);
        }

        public async Task<bool> BatchInsertOrUpdate(List<DouyinVideo> videos)
        {
            // 边界处理：传入列表为空直接返回成功
            if (videos == null || !videos.Any())
                return true;

            return await WithVideoMutationLockAsync(async () =>
            {
                // 1. 提取所有AwemeId（无需去重，用户保证无重复）
                videos = videos.GroupBy(v => v.AwemeId).Select(g => g.Last()).ToList();
                var allAwemeIds = videos.Select(v => v.AwemeId).ToList();

            // 2. 查询数据库中已存在的视频记录（用于后续更新）
                var existingVideos = (await _dyCollectVideoRepository
                    .Query(x => allAwemeIds.Contains(x.AwemeId))
                    .ToListAsync())
                    .GroupBy(x => x.AwemeId)
                    .Select(g => g.OrderByDescending(x => x.SyncTime).First())
                    .ToList();
                var oldStatisticSnapshots = existingVideos.Select(CloneStatisticFields).ToList();

            // 3. 分拆数据集：不存在的（插入）、已存在的（更新）
                var existingAwemeIdSet = existingVideos.Select(v => v.AwemeId).ToHashSet();
                var videosToInsert = videos
                    .Where(v => !existingAwemeIdSet.Contains(v.AwemeId))
                    .ToList();
                var videosToUpdate = videos
                    .Where(v => existingAwemeIdSet.Contains(v.AwemeId))
                    .ToList();
                var updateMap = videosToUpdate.GroupBy(v => v.AwemeId).ToDictionary(g => g.Key, g => g.First());

            // 4. 事务包裹：确保插入/更新原子性
                var transaction = await _dyCollectVideoRepository.UseTranAsync(async () =>
                {
                    int insertedCount = 0;
                    int updatedCount = 0;

               // 5. 批量插入新记录
                    if (videosToInsert.Any())
                    {
                        insertedCount = await _dyCollectVideoRepository.InsertRangeAsync(videosToInsert);
                        if (insertedCount != videosToInsert.Count)
                            throw new InvalidOperationException($"视频批量新增数量不一致：期望 {videosToInsert.Count}，实际 {insertedCount}");
                    }

               // 6. 批量更新已存在记录（核心逻辑）
                    if (videosToUpdate.Any())
                    {
                   // 遍历已存在实体，赋值需要更新的字段
                        foreach (var existingVideo in existingVideos)
                        {
                            if (updateMap.TryGetValue(existingVideo.AwemeId, out var updateData))
                            {
                                existingVideo.VideoSavePath = updateData.VideoSavePath;
                                existingVideo.VideoCoverSavePath = updateData.VideoCoverSavePath;
                                existingVideo.ViedoType = updateData.ViedoType;
                                existingVideo.FileHash = updateData.FileHash;
                                existingVideo.FileSize = updateData.FileSize;
                                existingVideo.SavedFiles = updateData.SavedFiles;
                                existingVideo.FileSizeStatus = updateData.FileSizeStatus;
                                existingVideo.OnlyImgOrOnlyMp3 = updateData.OnlyImgOrOnlyMp3;
                                existingVideo.IsMergeVideo = updateData.IsMergeVideo;
                                existingVideo.DynamicVideos = updateData.DynamicVideos;
                                existingVideo.VideoTitle = updateData.VideoTitle;
                                existingVideo.CateId = updateData.CateId;
                                existingVideo.CateXId = updateData.CateXId;
                                existingVideo.CookieId = updateData.CookieId;
                                existingVideo.SyncTime = updateData.SyncTime;
                            }
                        }
                    // 批量更新数据库
                        updatedCount = await _dyCollectVideoRepository.UpdateRangeAsync(existingVideos);
                    }

                    // 同一作品允许同时属于喜欢/收藏/关注/合集/短剧：记录分类关联，但不复制视频文件。
                    var membershipRows = new List<DouyinVideoCategory>();
                    foreach (var inserted in videosToInsert)
                    {
                        if (!string.IsNullOrWhiteSpace(inserted.Id))
                            membershipRows.Add(BuildMembership(inserted, inserted.ViedoType, inserted.CateId, inserted.CateXId));
                    }
                    foreach (var existing in existingVideos)
                    {
                        var source = updateMap.TryGetValue(existing.AwemeId, out var updated) ? updated : existing;
                        membershipRows.Add(BuildMembership(existing, source.ViedoType, source.CateId, source.CateXId));
                    }
                    await UpsertCategoryMembershipsAsync(membershipRows);

                    await videoStatisticsService.ApplyChangesAsync(
                        oldStatisticSnapshots,
                        videosToInsert.Concat(existingVideos));
                }, ex =>
                {
                    Serilog.Log.Error(ex, "批量插入/更新抖音视频失败，AwemeIds：{AwemeIds}", string.Join(",", allAwemeIds));
                });
                return transaction;
            });
        }

        public async Task<bool> UpdateOne(DouyinVideo video)
        {
            if (video == null)
                return false;

            return await WithVideoMutationLockAsync(async () =>
            {
                var oldVideo = await _dyCollectVideoRepository.GetByIdAsync(video.Id);
                if (oldVideo == null)
                    return false;

                return await _dyCollectVideoRepository.UseTranAsync(async () =>
                {
                    // MySQL 对“值未变化”的 UPDATE 可能返回 0，不能据此判断事务失败。
                    await _dyCollectVideoRepository.UpdateAsync(video);
                    await videoStatisticsService.ApplyChangesAsync(new[] { oldVideo }, new[] { video });
                }, ex => Log.Error(ex, "更新视频及统计失败：VideoId={VideoId}", video.Id));
            });
        }

        public async Task<VideoStaticsDto> GetStatics()
        {
            return await videoStatisticsService.GetStaticsAsync();
        }

        public async Task<(List<VideoStaticsItemDto> list, int totalCount, long maxCount)> GetAuthorStaticsPagedAsync(
            int pageIndex,
            int pageSize,
            bool descending = true)
        {
            pageIndex = Math.Max(1, pageIndex);
            pageSize = Math.Clamp(pageSize, 10, 100);
            var (list, totalCount) = await videoStatisticsService.GetAuthorsPagedAsync(pageIndex, pageSize, descending: descending);
            var maxCount = await videoStatisticsService.GetMaximumAuthorCountAsync();
            return (list, totalCount, maxCount);
        }

        public async Task<(List<VideoStaticsItemDto> list, int totalCount)> SearchAuthorOptionsAsync(
            string keyword,
            int take = 10)
        {
            take = Math.Clamp(take, 1, 10);
            return await videoStatisticsService.GetAuthorsPagedAsync(1, take, keyword?.Trim());
        }

        /// <summary>
        /// 
        /// </summary>
        /// <param name="awemeId"></param>
        /// <returns></returns>
        public async Task<DouyinVideo> GetByAwemeId(string awemeId)
        {
            return await _dyCollectVideoRepository.GetFirstAsync(x => x.AwemeId == awemeId);
        }

        internal async Task<List<DouyinVideo>> GetByAwemeIds(IEnumerable<string> awemeIds)
        {
            var ids = awemeIds?
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct()
                .ToList() ?? new List<string>();

            if (!ids.Any())
            {
                return new List<DouyinVideo>();
            }

            return await _dyCollectVideoRepository.GetListAsync(x => ids.Contains(x.AwemeId));
        }

        /// <summary>
        /// 
        /// </summary>
        /// <param name="dto"></param>
        /// <returns></returns>
        public async Task<(List<DouyinVideo> list, int totalCount)> GetPagedAsync(DouyinVideoPageRequestDto dto)
        {
            return await _dyCollectVideoRepository.GetPagedAsync(dto);
        }

        public async Task<(List<DouyinVideo> list, int totalCount)> GetAuthorVideosPagedAsync(
            string authorId,
            string authorName,
            int pageIndex,
            int pageSize,
            string title = null,
            string tag1 = null)
        {
            pageIndex = Math.Max(1, pageIndex);
            pageSize = Math.Clamp(pageSize, 1, 100);
            return await _dyCollectVideoRepository.GetAuthorVideosPagedAsync(
                authorId, authorName, pageIndex, pageSize, title, tag1);
        }

        public async Task<List<AuthorVideoTagDto>> GetAuthorVideoTagsAsync(string authorId, string authorName)
        {
            return await _dyCollectVideoRepository.GetAuthorVideoTagsAsync(authorId, authorName);
        }

        public async Task<List<DouyinVideo>> GetAllAsync()
        {
            return await _dyCollectVideoRepository.GetAllAsync();
        }

        /// <summary>
        /// 「我的抖音」信息流
        /// </summary>
        public async Task<(List<DouyinFeedItemDto> list, int totalCount)> GetFeedAsync(DouyinFeedRequestDto dto)
        {
            dto ??= new DouyinFeedRequestDto();
            dto.PageIndex = Math.Max(1, dto.PageIndex);
            dto.PageSize = Math.Clamp(dto.PageSize, 1, 60);
            dto.Keyword = dto.Keyword?.Trim();

            var (videos, totalCount) = await _dyCollectVideoRepository.GetFeedPagedAsync(dto);
            var videoIds = videos.Select(x => x.Id).Where(id => !string.IsNullOrWhiteSpace(id)).ToList();
            var membershipTypes = await GetMembershipTypeNamesAsync(videoIds);
            var list = videos.Select(video =>
            {
                var type = DouyinFeedTypes.FromVideoType(video.ViedoType);
                var names = BuildVisibleTypeNames(video.ViedoType, membershipTypes.TryGetValue(video.Id, out var extra) ? extra : null);
                return new DouyinFeedItemDto
                {
                    Id = video.Id,
                    Title = video.VideoTitle,
                    Author = video.Author,
                    AuthorId = video.AuthorId,
                    Type = type,
                    TypeName = DouyinFeedTypes.GetName(type),
                    TypeNames = names,
                    CreateTime = video.CreateTime,
                    SyncTime = video.SyncTime,
                    Resolution = video.Resolution,
                    FileSize = video.FileSize,
                    IsImagePost = video.IsMergeVideo == 1
                };
            }).ToList();
            return (list, totalCount);
        }

        /// <summary>
        /// 「我的抖音」页头部的账号列表和各分类数量
        /// </summary>
        public async Task<DouyinFeedSummaryDto> GetFeedSummaryAsync(string cookieId, string authorId = null)
        {
            var counts = await _dyCollectVideoRepository.GetFeedTypeCountsAsync(cookieId, authorId);
            int Count(string type) => counts
                .Where(x => DouyinFeedTypes.FromVideoType(x.Key) == type)
                .Sum(x => x.Value);

            var cookies = await douyinCookieRepository.GetAllAsync();
            return new DouyinFeedSummaryDto
            {
                Accounts = cookies
                    .Select(x => new DouyinFeedAccountDto { Id = x.Id, Name = x.UserName })
                    .ToList(),
                Total = await _dyCollectVideoRepository.GetFeedTotalCountAsync(cookieId, authorId),
                Favorite = Count(DouyinFeedTypes.Favorite),
                Collect = Count(DouyinFeedTypes.Collect),
                Follow = Count(DouyinFeedTypes.Follow),
                FollowAuthors = string.IsNullOrWhiteSpace(authorId)
                    ? await _dyCollectVideoRepository.GetFollowAuthorCountAsync(cookieId)
                    : 0,
                Mix = Count(DouyinFeedTypes.Mix),
                Series = Count(DouyinFeedTypes.Series),
                Authors = string.IsNullOrWhiteSpace(authorId) ? await _dyCollectVideoRepository.GetFeedAuthorCountAsync(cookieId) : 1
            };
        }

        public async Task<List<DouyinCollectionCardDto>> GetCollectionCardsAsync(string cookieId, string type = null)
        {
            var requested = (type ?? string.Empty).Trim().ToLowerInvariant();
            var targetTypes = requested == DouyinFeedTypes.Mix
                ? new[] { VideoTypeEnum.dy_mix }
                : requested == DouyinFeedTypes.Series
                    ? new[] { VideoTypeEnum.dy_series }
                    : new[] { VideoTypeEnum.dy_collects, VideoTypeEnum.dy_custom_collect };
            var isMixLike = requested == DouyinFeedTypes.Mix || requested == DouyinFeedTypes.Series;

            var rows = await sqlSugarClient.Queryable<DouyinVideo>()
                .Where(x => x.VideoSavePath != null && x.VideoSavePath.EndsWith(".mp4"))
                .WhereIF(!string.IsNullOrWhiteSpace(cookieId), x => x.CookieId == cookieId)
                .OrderBy(x => x.SyncTime, OrderByType.Desc)
                .Select(x => new DouyinVideo { Id = x.Id, CateId = x.CateId, CateXId = x.CateXId, ViedoType = x.ViedoType })
                .ToListAsync();
            var rowIds = rows.Select(x => x.Id).Where(id => !string.IsNullOrWhiteSpace(id)).ToList();
            var memberships = await sqlSugarClient.Queryable<DouyinVideoCategory>()
                .Where(x => x.VideoId != null && x.VideoId != "")
                .Select(x => new DouyinVideoCategory { VideoId = x.VideoId, Type = x.Type, CateId = x.CateId, CateXId = x.CateXId })
                .ToListAsync();
            var byVideo = memberships.Where(x => rowIds.Contains(x.VideoId))
                .GroupBy(x => x.VideoId).ToDictionary(g => g.Key, g => g.ToList());

            var categoryTypes = isMixLike
                ? (requested == DouyinFeedTypes.Mix ? new[] { VideoTypeEnum.dy_mix } : new[] { VideoTypeEnum.dy_series })
                : new[] { VideoTypeEnum.dy_custom_collect };
            var categories = await sqlSugarClient.Queryable<DouyinCollectCate>()
                .Where(x => categoryTypes.Contains(x.CateType))
                .WhereIF(!string.IsNullOrWhiteSpace(cookieId), x => x.CookieId == cookieId)
                .ToListAsync();

            var names = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var category in categories)
            {
                var key = !string.IsNullOrWhiteSpace(category.XId) ? category.XId : category.Id;
                if (!string.IsNullOrWhiteSpace(key)) names[key] = category.Name;
            }

            var groups = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var category in categories)
            {
                var key = !string.IsNullOrWhiteSpace(category.XId) ? category.XId : category.Id;
                if (!string.IsNullOrWhiteSpace(key) && !groups.ContainsKey(key)) groups[key] = new List<string>();
            }

            void AddToGroup(string key, string videoId)
            {
                if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(videoId)) return;
                if (!groups.TryGetValue(key, out var ids)) groups[key] = ids = new List<string>();
                if (!ids.Contains(videoId)) ids.Add(videoId);
            }

            foreach (var row in rows)
            {
                byVideo.TryGetValue(row.Id, out var links);
                if (isMixLike)
                {
                    var target = targetTypes[0];
                    if (row.ViedoType == target && !string.IsNullOrWhiteSpace(row.CateXId ?? row.CateId))
                        AddToGroup(!string.IsNullOrWhiteSpace(row.CateXId) ? row.CateXId : row.CateId, row.Id);
                    foreach (var link in links?.Where(x => x.Type == target) ?? Enumerable.Empty<DouyinVideoCategory>())
                        AddToGroup(!string.IsNullOrWhiteSpace(link.CateXId) ? link.CateXId : link.CateId, row.Id);
                    continue;
                }

                if (row.ViedoType == VideoTypeEnum.dy_collects)
                    AddToGroup("default", row.Id);
                else if (row.ViedoType == VideoTypeEnum.dy_custom_collect)
                    AddToGroup(!string.IsNullOrWhiteSpace(row.CateXId) ? row.CateXId : (!string.IsNullOrWhiteSpace(row.CateId) ? row.CateId : "ungrouped"), row.Id);

                foreach (var link in links ?? new List<DouyinVideoCategory>())
                {
                    if (link.Type == VideoTypeEnum.dy_collects)
                        AddToGroup("default", row.Id);
                    else if (link.Type == VideoTypeEnum.dy_custom_collect)
                        AddToGroup(!string.IsNullOrWhiteSpace(link.CateXId) ? link.CateXId : (!string.IsNullOrWhiteSpace(link.CateId) ? link.CateId : "ungrouped"), row.Id);
                }
            }

            return groups.Select(group => new DouyinCollectionCardDto
            {
                Id = group.Key,
                Name = group.Key == "default" ? "默认收藏夹" :
                    group.Key == "ungrouped" ? "未分组收藏" :
                    names.TryGetValue(group.Key, out var name) ? name :
                    (requested == DouyinFeedTypes.Mix ? "合集" : requested == DouyinFeedTypes.Series ? "短剧" : "收藏夹"),
                Count = group.Value.Count,
                CoverIds = group.Value.Take(6).ToList()
            })
            .OrderByDescending(x => x.Count)
            .ThenBy(x => x.Name)
            .ToList();
        }

        /// <summary>
        /// 「我的抖音」博主列表：每个博主本地有多少个可播放的视频
        /// </summary>
        public async Task<(List<DouyinFeedAuthorDto> list, int totalCount)> GetFeedAuthorsAsync(DouyinFeedAuthorRequestDto dto)
        {
            dto ??= new DouyinFeedAuthorRequestDto();
            dto.PageIndex = Math.Max(1, dto.PageIndex);
            dto.PageSize = Math.Clamp(dto.PageSize, 1, 60);

            return await _dyCollectVideoRepository.GetFeedAuthorsPageAsync(
                dto.CookieId, dto.Keyword, dto.Order, dto.PageIndex, dto.PageSize,
                dto.Type, dto.CollectionId);
        }

        /// <summary>
        /// 关注的博主的视频如果配置为视频标题作为文件名，生成文件名
        /// </summary>
        /// <param name="AuthorId"></param>
        /// <param name="ViedoNameSimplify"></param>
        /// <returns></returns>
        public (string, string) GetUperLastViedoFileName(string AuthorId, string ViedoNameSimplify)
        {

            return _dyCollectVideoRepository.GetUperLastViedoFileName(AuthorId, ViedoNameSimplify);
        }

        /// <summary>
        /// 根据ID获取视频信息
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        public async Task<DouyinVideo> GetById(string id)
        {
            return await _dyCollectVideoRepository.GetByIdAsync(id);
        }

        /// <summary>
        /// 重新下载选中的视频
        /// </summary>
        /// <param name="dto">重新下载请求DTO（包含待处理视频ID列表）</param>
        /// <returns>是否执行成功（true=流程执行完成，false=无有效数据或执行失败）</returns>
        /// <exception cref="ArgumentNullException">DTO或ID列表为空时抛出</exception>
        /// <exception cref="IOException">文件操作失败时抛出（可根据业务调整处理方式）</exception>
        public async Task<bool> ReDownloadViedoAsync(ReDownViedoDto dto, bool forever = false, List<string> errorSink = null)
        {
            // 1. 严格参数校验（避免无效流程）
            if (dto == null)
                throw new ArgumentNullException(nameof(dto), "重新下载请求DTO不能为空");
            if (dto.Ids == null || !dto.Ids.Any())
            {
                Serilog.Log.Error("重新下载视频失败：待处理视频ID列表为空");
                return false;
            }

            // 2. 查询有效视频记录（去重+非空校验，避免无效处理）
            var videoIds = dto.Ids.Distinct().ToList(); // 去重，减少数据库查询和操作
            var videos = await _dyCollectVideoRepository.GetByIds(videoIds);
            if (videos == null || !videos.Any())
            {
                Serilog.Log.Information("未查询到有效视频记录：Ids={0}", string.Join(",", videoIds));
                return false;
            }

            // 3. 构建重新下载记录（提前准备数据，避免事务内耗时操作）
            var reDownList = new List<DouyinReDownload>();
            var filePathsToDelete = new List<DouyinVideo>(); // 收集待删除文件所属视频，统一处理
            var audioExportIdsToDelete = new List<string>();
            var permanentDeleteErrors = new List<string>();
            errorSink ??= new List<string>();

            foreach (var video in videos)
            {
                // 永久删除必须先确认磁盘文件和伴生音频删除成功；失败的记录保留，避免“界面已删、文件还在”。
                if (forever)
                {
                    var audioCleanup = await DeleteAudioExportFilesForVideoAsync(video.Id);
                    if (audioCleanup.Errors.Count > 0)
                    {
                        permanentDeleteErrors.AddRange(audioCleanup.Errors.Select(x => $"《{video.VideoTitle}》{x}"));
                        continue;
                    }

                    var cleanup = VideoFileCleaner.DeleteVideoFilesWithResult(video);
                    permanentDeleteErrors.AddRange(cleanup.Errors.Select(x => $"《{video.VideoTitle}》{x}"));

                    if (cleanup.Success)
                    {
                        filePathsToDelete.Add(video);
                        audioExportIdsToDelete.AddRange(audioCleanup.RecordIds);
                    }
                    continue;
                }

                filePathsToDelete.Add(video);

                // 跳过无保存路径的视频（避免无效文件操作）
                if (string.IsNullOrWhiteSpace(video.VideoSavePath))
                {
                    Serilog.Log.Information("视频无保存路径，跳过重新下载记录：VideoId={0}", video.Id);
                    continue;
                }

                // 构建重新下载记录
                reDownList.Add(new DouyinReDownload
                {
                    Id = IdGener.GetLong().ToString(),
                    CreateTime = DateTime.UtcNow, // 统一使用UTC时间，避免时区问题
                    Status = 0, // 0=待下载（建议用枚举替代魔法值）
                    SavePath = video.VideoSavePath,
                    ViedoId = video.AwemeId,
                    CookieId = video.CookieId
                });
            }

            // 普通重新下载必须有有效路径；永久删除允许只有数据库记录、没有本地文件。
            if (!forever && !reDownList.Any())
            {
                Serilog.Log.Information("无有效重新下载记录需要创建：VideoIds={0}", string.Join(",", videoIds));
                return false;
            }

            if (forever && filePathsToDelete.Count == 0)
            {
                errorSink.AddRange(permanentDeleteErrors);
                Serilog.Log.Error("永久删除视频文件全部失败：Ids={0}，Errors={1}", string.Join(",", videoIds), string.Join(" | ", permanentDeleteErrors));
                return false;
            }

            try
            {
                // 4. 数据库操作（事务保证一致性：创建重新下载记录 + 删除原视频记录必须同时成功/失败）
                var transactionResult = await WithVideoMutationLockAsync(() =>
                    _dyCollectVideoRepository.UseTranAsync(async () =>
                    {
                        // 4.1 普通重新下载才入队；永久删除不得留下下载任务。
                        if (!forever && reDownList.Count > 0)
                            _dyCollectVideoRepository.InsertReDowns(reDownList);
                        // 4.2 批量删除原视频记录并同步扣减统计；永久删除只删磁盘清理成功的记录。
                        var videosToDelete = filePathsToDelete;
                        var actualDeleteIds = videosToDelete.Select(v => v.Id).ToList();
                        var deletedCount = await _dyCollectVideoRepository.DeleteByIdsAsync(actualDeleteIds);
                        if (deletedCount != videosToDelete.Count)
                            throw new InvalidOperationException($"视频批量删除数量不一致：期望 {videosToDelete.Count}，实际 {deletedCount}");
                        await RemoveCategoryMembershipsAsync(actualDeleteIds);
                        await videoStatisticsService.ApplyChangesAsync(videosToDelete, Array.Empty<DouyinVideo>());

                        if (forever && audioExportIdsToDelete.Count > 0)
                            await sqlSugarClient.Deleteable<AudioExport>().In(audioExportIdsToDelete).ExecuteCommandAsync();

                        if (!forever)
                        {
                            // Re-download must invalidate category boundaries, otherwise historical
                            // items are invisible to custom folders and get picked up by default collection.
                            var categoryIds = videosToDelete.Select(x => x.CateId).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
                            var accountIds = videosToDelete.Where(x => x.ViedoType is VideoTypeEnum.dy_collects or VideoTypeEnum.dy_custom_collect)
                                .Select(x => x.CookieId).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
                            if (accountIds.Count > 0)
                            {
                                var customIds = await sqlSugarClient.Queryable<DouyinCollectCate>()
                                    .Where(x => accountIds.Contains(x.CookieId) && x.CateType == VideoTypeEnum.dy_custom_collect && x.Sync)
                                    .Select(x => x.Id).ToListAsync();
                                categoryIds.AddRange(customIds);
                            }
                            await new DouyinCollectCateRepository(sqlSugarClient).RestartSyncScanAsync(categoryIds.Distinct().ToList());
                        }
                    }, e =>
                    {
                        Serilog.Log.Error(e, "数据库事务执行失败：Ids={0}", string.Join(",", videoIds));
                    }));


                if (!transactionResult)
                {
                    var message = "数据库事务失败，已保留视频记录";
                    errorSink.Add(message);
                    Serilog.Log.Error(message);
                    return false;
                }

                if (forever && filePathsToDelete.Count > 0)
                {
                    var archivedCount = await AddDeleteVideo(filePathsToDelete);
                    Serilog.Log.Information("批量永久删除视频完成：博主={Author}，数据库记录={Count}，删除档案={Archived}",
                        filePathsToDelete.FirstOrDefault()?.Author, filePathsToDelete.Count, archivedCount);
                }

                // 5. 普通重新下载在删库后清理旧文件；永久删除已在事务前完成磁盘清理，避免“先删库后删文件”的假删除。
                if (!forever)
                {
                    // 删除视频的同时清理动态片段、图文/音频、封面和 NFO，并向上清理空目录，避免留下多层空文件夹。
                    foreach (var video in filePathsToDelete)
                    {
                        try
                        {
                            var deleted = VideoFileCleaner.DeleteVideoFiles(video);
                            Serilog.Log.Information("视频及关联文件删除完成：VideoId={VideoId}，删除文件数={Count}", video.Id, deleted);
                        }
                        catch (UserPathException ex)
                        {
                            Serilog.Log.Warning("跳过不在授权目录内的视频文件删除：{Reason}", ex.Message);
                        }
                        catch (Exception ex)
                        {
                            Serilog.Log.Error(ex, "视频文件删除失败：VideoId={VideoId}，Path={Path}", video.Id, video.VideoSavePath);
                        }
                    }
                }

                //var CookieIds = reDownList.Select(x => x.CookieId).Distinct();
                //foreach (var ck in CookieIds)
                //{
                //    var cookie = douyinCookieRepository.GetById(ck);
                //    if (cookie == null)
                //        continue;
                //    var viedoTypes = videos.Where(x => x.CookieId == ck).Select(x => x.ViedoType).Distinct();

                //    //if (viedoTypes != null && viedoTypes.Any())
                //    //{
                //    //    foreach (VideoTypeEnum item in viedoTypes)
                //    //    {
                //    //        switch (item)
                //    //        {
                //    //            case VideoTypeEnum.dy_favorite:
                //    //                cookie.FavHasSyncd = 0;
                //    //                break;
                //    //            case VideoTypeEnum.dy_collects:
                //    //                cookie.CollHasSyncd = 0;
                //    //                break;
                //    //            case VideoTypeEnum.dy_follows:
                //    //                cookie.UperSyncd = 0;
                //    //                break;
                //    //            case VideoTypeEnum.ImageVideo:
                //    //                break;
                //    //            default:
                //    //                break;
                //    //        }
                //    //    }
                //    //}
                //    await douyinCookieRepository.UpdateAsync(cookie);

                //}
                if (!forever)
                    Serilog.Log.Information("重新下载视频流程执行完成：成功创建{0}条重新下载记录，删除{1}个文件,等待重新下载...", reDownList.Count, filePathsToDelete.Count);

                if (forever && permanentDeleteErrors.Count > 0)
                {
                    errorSink.AddRange(permanentDeleteErrors);
                    Serilog.Log.Error("部分视频文件删除失败，已保留对应记录：{Errors}", string.Join(" | ", permanentDeleteErrors));
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                errorSink.Add(ex.Message);
                Serilog.Log.Error(ex, "重新下载视频执行失败：Ids={0}", string.Join(",", videoIds));
                return false;
            }
        }



        public async Task<List<DouyinVideoTopDto>> GetLastSyncTop(int top = 5)
        {
            return await _dyCollectVideoRepository.GetTopsOrderBySyncTime(top);
        }
        /// <summary>
        /// 
        /// </summary>
        /// <returns></returns>
        public async Task<List<VideoChartItemDto>> GetChartData(int day = 7)
        {

            var end = DateTime.Today.AddDays(1);
            var start = end.AddDays(-day);
            var list = await sqlSugarClient.Queryable<DouyinVideo>()
                .Where(x => x.SyncTime >= start && x.SyncTime < end)
                .Select(x => new { x.SyncTime, x.ViedoType, x.FileHash })
                .ToListAsync();

            var resultData = list.GroupBy(x => x.SyncTime.ToString("yyyyMMdd")).Select(g => new VideoChartItemDto
            {
                Date = g.Key,
                Collect = g.Count(x => x.ViedoType == VideoTypeEnum.dy_collects || x.ViedoType == VideoTypeEnum.dy_custom_collect),
                Favorite = g.Count(x => x.ViedoType == VideoTypeEnum.dy_favorite),
                Follow = g.Count(x => x.ViedoType == VideoTypeEnum.dy_follows),
                Graphic = g.Count(x => string.IsNullOrEmpty(x.FileHash)),
                Mix = g.Count(x => x.ViedoType == VideoTypeEnum.dy_mix),
                Series = g.Count(x => x.ViedoType == VideoTypeEnum.dy_series),
            }).OrderBy(x=>x.Date)
              .ToList();
            return resultData;
        }

        public Task<bool> IsStatisticsReadyAsync() => videoStatisticsService.IsCategorySizeReadyAsync();

        public Task<bool> RebuildStatisticsAsync() => WithVideoMutationLockAsync(async () =>
        {
            await videoStatisticsService.RebuildAsync();
            return true;
        });

        public async Task<object> GetTagBubbles(int days = 0)
        {
            if (days != 0 && days != 7 && days != 30)
                throw new ArgumentOutOfRangeException(nameof(days));
            if (days == 0)
                return await videoStatisticsService.GetAllTagBubblesAsync();
            var end = DateTime.Today.AddDays(1);
            var start = end.AddDays(-days);
            var rows = await sqlSugarClient.Queryable<DouyinVideo>()
                .Where(v => v.SyncTime >= start && v.SyncTime < end && v.Tag1 != null && v.Tag1 != "")
                .GroupBy(v => v.Tag1)
                .Select(v => new
                {
                    v.Tag1,
                    Count = SqlFunc.AggregateCount(v.Id),
                    Bytes = SqlFunc.AggregateSum(v.FileSize)
                }).ToListAsync();

            return rows.Where(v => !string.IsNullOrWhiteSpace(v.Tag1))
                .GroupBy(v => v.Tag1.Trim())
                .Select(g => new { name = g.Key, count = g.Sum(v => v.Count), bytes = g.Sum(v => v.Bytes) })
                .OrderByDescending(t => t.bytes).ThenBy(t => t.name).ToList();
        }

        /// <summary>
        /// 近一年的每日同步数量，用于看板的年度活跃度热力图。
        /// </summary>
        public async Task<object> GetSyncActivity(int days = 365)
        {
            days = Math.Clamp(days, 30, 730);
            var today = DateTime.Today;
            var start = today.AddDays(-(days - 1));

            var syncTimes = await sqlSugarClient.Queryable<DouyinVideo>()
                .Where(v => v.SyncTime >= start)
                .Select(v => v.SyncTime)
                .ToListAsync();

            var daily = syncTimes
                .GroupBy(t => t.Date)
                .ToDictionary(g => g.Key, g => g.Count());

            var list = new List<object>(days);
            for (var day = start; day <= today; day = day.AddDays(1))
            {
                list.Add(new { date = day.ToString("yyyy-MM-dd"), count = daily.TryGetValue(day, out var count) ? count : 0 });
            }

            return new
            {
                start = start.ToString("yyyy-MM-dd"),
                end = today.ToString("yyyy-MM-dd"),
                total = syncTimes.Count,
                days = list
            };
        }

        /// <summary>
        /// 删除无效记录（记录存在，用户手动把目录下的视频删了的情况，视频记录依然存在）
        /// </summary>
        /// <returns></returns>
        public async Task<List<DeleteInvalidVideoDto>> DeleteInvalidVideo()
        {
            var videos = await _dyCollectVideoRepository.GetAllAsync();
            List<DeleteInvalidVideoDto> vList = new List<DeleteInvalidVideoDto>();

            List<string> douyinVideoIds = new List<string>();
            List<DouyinVideo> videosToDelete = new List<DouyinVideo>();
            foreach (var v in videos)
            {
                if (!File.Exists(v.VideoSavePath))
                {
                    douyinVideoIds.Add(v.Id);
                    videosToDelete.Add(v);
                    vList.Add(new DeleteInvalidVideoDto { AwId = v.AwemeId, Title = v.VideoTitle, Path = v.VideoSavePath });
                }
            }

            if (douyinVideoIds.Any())
            {
                await WithVideoMutationLockAsync(() =>
                    _dyCollectVideoRepository.UseTranAsync(async () =>
                    {
                        var deletedCount = await _dyCollectVideoRepository.DeleteByIdsAsync(douyinVideoIds);
                        if (deletedCount != videosToDelete.Count)
                            throw new InvalidOperationException($"无效视频删除数量不一致：期望 {videosToDelete.Count}，实际 {deletedCount}");
                        await RemoveCategoryMembershipsAsync(douyinVideoIds);
                        await videoStatisticsService.ApplyChangesAsync(videosToDelete, Array.Empty<DouyinVideo>());
                    }, ex => Log.Error(ex, "删除无效视频及更新统计失败，数量={Count}", videosToDelete.Count)));
            }

            return vList;
        }

        /// <summary>
        /// 根据博主ID获取视频列表
        /// </summary>
        /// <param name="uperUid"></param>
        /// <returns></returns>
        internal async Task<List<DouyinVideo>> GetByAuthorId(string uperUid)
        {
            return await _dyCollectVideoRepository.GetListAsync(x => x.DyUserId == uperUid);
        }


        internal async Task<int> AddDeleteVideo(List<DouyinVideo> videos)
        {
            var deletes = videos.Select(video => new DouyinVideoDelete
            {
                ViedoId = video.AwemeId,
                VideoTitle = video.VideoTitle,
                VideoSavePath = video.VideoSavePath,
                Id = IdGener.GetLong().ToString(),
                DeleteTime = DateTime.Now
            })?.ToList();

            return await sqlSugarClient.Insertable<DouyinVideoDelete>(deletes).ExecuteCommandAsync();
        }

        /// <summary>
        /// 彻底删除视频：同步删除视频、伴生文件和音频导出，文件删除失败的记录保留并返回错误。
        /// </summary>
        /// <param name="Ids"></param>
        /// <param name="errors">可选错误收集器，供控制器把具体失败原因返回前端。</param>
        /// <returns></returns>
        public async Task<bool> RealDeleteVideos(List<string> Ids, List<string> errors = null)
        {
            if (Ids == null || !Ids.Any())
                return false;

            var videos = await _dyCollectVideoRepository.GetListAsync(x => Ids.Contains(x.Id));
            if (videos == null || videos.Count == 0)
            {
                Serilog.Log.Error("没有查询到可删除的视频");
                return false;
            }

            errors ??= new List<string>();
            var allSucceeded = true;

            // 分批同步处理，避免大博主一次事务过大；不再后台“假成功”，前端必须等待真实删除结果。
            foreach (var chunk in videos.Chunk(30))
            {
                var chunkErrors = new List<string>();
                var succeeded = await ReDownloadViedoAsync(
                    new ReDownViedoDto { Ids = chunk.Select(x => x.Id).ToList() },
                    forever: true,
                    chunkErrors);

                errors.AddRange(chunkErrors);
                if (!succeeded)
                {
                    allSucceeded = false;
                    Serilog.Log.Error("批量永久删除视频失败，博主：{Author}，错误：{Errors}",
                        chunk.FirstOrDefault()?.Author, string.Join(" | ", chunkErrors));
                }
            }

            return allSucceeded;
        }

        private static DouyinVideoCategory BuildMembership(DouyinVideo video, VideoTypeEnum type, string cateId, string cateXId)
        {
            var videoId = video?.Id ?? string.Empty;
            var cateKey = !string.IsNullOrWhiteSpace(cateId) ? cateId : (cateXId ?? string.Empty);
            return new DouyinVideoCategory
            {
                Id = $"{videoId}:{(int)type}:{cateKey}",
                VideoId = videoId,
                AwemeId = video?.AwemeId,
                CookieId = video?.CookieId,
                Type = type,
                CateId = string.IsNullOrWhiteSpace(cateId) ? null : cateId,
                CateXId = string.IsNullOrWhiteSpace(cateXId) ? null : cateXId,
                UpdatedAt = DateTime.Now
            };
        }

        private async Task UpsertCategoryMembershipsAsync(IEnumerable<DouyinVideoCategory> rows)
        {
            var list = (rows ?? Enumerable.Empty<DouyinVideoCategory>())
                .Where(x => !string.IsNullOrWhiteSpace(x.VideoId))
                .GroupBy(x => x.Id).Select(g => g.First()).ToList();
            if (list.Count == 0) return;
            var ids = list.Select(x => x.Id).ToList();
            var existing = await sqlSugarClient.Queryable<DouyinVideoCategory>()
                .Where(x => ids.Contains(x.Id)).ToListAsync();
            var existingIds = existing.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
            var toInsert = list.Where(x => !existingIds.Contains(x.Id)).ToList();
            if (toInsert.Count > 0)
                await sqlSugarClient.Insertable(toInsert).ExecuteCommandAsync();
        }

        /// <summary>给已存在的本地视频补记一个分类关联，不重新下载也不复制文件。</summary>
        public async Task AddCategoryMembershipAsync(DouyinVideo video, VideoTypeEnum type, string cateId = null, string cateXId = null)
        {
            if (video == null || string.IsNullOrWhiteSpace(video.Id)) return;
            var row = BuildMembership(video, type, cateId, cateXId);
            await WithVideoMutationLockAsync(async () =>
            {
                var existing = await sqlSugarClient.Queryable<DouyinVideoCategory>().InSingleAsync(row.Id);
                if (existing == null)
                    await sqlSugarClient.Insertable(row).ExecuteCommandAsync();
                else if (existing.CateId != row.CateId || existing.CateXId != row.CateXId)
                {
                    existing.CateId = row.CateId;
                    existing.CateXId = row.CateXId;
                    existing.UpdatedAt = DateTime.Now;
                    await sqlSugarClient.Updateable(existing).ExecuteCommandAsync();
                }
                return true;
            });
        }

        private async Task RemoveCategoryMembershipsAsync(IEnumerable<string> videoIds)
        {
            var ids = (videoIds ?? Enumerable.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
            if (ids.Count == 0) return;
            await sqlSugarClient.Deleteable<DouyinVideoCategory>().Where(x => ids.Contains(x.VideoId)).ExecuteCommandAsync();
        }

        public async Task<Dictionary<string, List<VideoTypeEnum>>> GetMembershipTypesAsync(IEnumerable<string> videoIds)
        {
            var ids = (videoIds ?? Enumerable.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
            if (ids.Count == 0) return new Dictionary<string, List<VideoTypeEnum>>();
            var rows = await sqlSugarClient.Queryable<DouyinVideoCategory>()
                .Where(x => ids.Contains(x.VideoId))
                .Select(x => new DouyinVideoCategory { VideoId = x.VideoId, Type = x.Type })
                .ToListAsync();
            return rows.GroupBy(x => x.VideoId).ToDictionary(g => g.Key, g => g.Select(x => x.Type).Distinct().ToList());
        }

        private async Task<Dictionary<string, List<VideoTypeEnum>>> GetMembershipTypeNamesAsync(List<string> videoIds)
            => await GetMembershipTypesAsync(videoIds);

        public static List<string> BuildVisibleTypeNames(VideoTypeEnum primaryType, IEnumerable<VideoTypeEnum> extraTypes)
        {
            var names = new List<string>();
            void Add(VideoTypeEnum type)
            {
                var name = DouyinFeedTypes.GetName(DouyinFeedTypes.FromVideoType(type));
                if (!string.IsNullOrWhiteSpace(name) && !names.Contains(name)) names.Add(name);
            }
            Add(primaryType);
            if (extraTypes != null)
                foreach (var type in extraTypes) Add(type);
            return names;
        }

        private static DouyinVideo CloneStatisticFields(DouyinVideo video)
        {
            return new DouyinVideo
            {
                Id = video.Id,
                AuthorId = video.AuthorId,
                Author = video.Author,
                AuthorAvatarUrl = video.AuthorAvatarUrl,
                Tag1 = video.Tag1,
                ViedoType = video.ViedoType,
                IsMergeVideo = video.IsMergeVideo,
                FileSize = video.FileSize
            };
        }

        internal static async Task<T> WithVideoMutationLockAsync<T>(Func<Task<T>> action)
        {
            await VideoMutationLock.WaitAsync();
            try
            {
                return await action();
            }
            finally
            {
                VideoMutationLock.Release();
            }
        }

    }
}

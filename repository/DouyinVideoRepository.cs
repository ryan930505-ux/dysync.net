using dy.net.extension;
using dy.net.model.dto;
using dy.net.model.entity;
using dy.net.utils;
using SqlSugar;
using System.Linq.Expressions;

namespace dy.net.repository
{
    public class DouyinVideoRepository : BaseRepository<DouyinVideo>
    {
        // 注入SQLSugar客户端
        public DouyinVideoRepository(ISqlSugarClient db) : base(db)
        {
        }




        public async Task<List<DouyinVideoTopDto>> GetTopsOrderBySyncTime(int top)
        {
            return await Db.Queryable<DouyinVideo>().Select(x => new DouyinVideoTopDto { Id = x.Id, Title = x.VideoTitle, Time = x.SyncTime.ToString("yyyy-MM-dd HH:mm:ss") }).Take(top).OrderByDescending(x => x.Time).ToListAsync();
        }
        /// <summary>
        /// 
        /// </summary>
        /// <param name="dto"></param>
        /// <returns></returns>
        public async Task<(List<DouyinVideo> list, int totalCount)> GetPagedAsync(DouyinVideoPageRequestDto dto)
        {
            DateTime? start, end;
            GetDateBetween(dto.Dates, out start, out end);

            DateTime? start2, end2;
            GetDateBetween(dto.Dates2, out start2, out end2);


            VideoTypeEnum? enumviedoType = null;
            if (!string.IsNullOrEmpty(dto.ViedoType) && dto.ViedoType != "*" && dto.ViedoType != "4")
            {
                enumviedoType = dto.ViedoType.ToVideoTypeEnum();
            }

            var where = this.Db.Queryable<DouyinVideo>()
                //.WhereIF(!string.IsNullOrWhiteSpace(title), x => x.VideoTitle.Contains(title))
                .WhereIF(!string.IsNullOrWhiteSpace(dto.Title), x => x.VideoTitle.Contains(dto.Title))
                .WhereIF(!string.IsNullOrWhiteSpace(dto.Author), x => x.Author.Contains(dto.Author))
                .WhereIF(!string.IsNullOrWhiteSpace(dto.Tag), x => x.Tag1 == dto.Tag)
                .WhereIF(start.HasValue, x => x.SyncTime >= start.Value)
                .WhereIF(end.HasValue, x => x.SyncTime <= end.Value)
                .WhereIF(start2.HasValue, x => x.CreateTime >= start2.Value)
                .WhereIF(end2.HasValue, x => x.CreateTime <= end2.Value)
                .WhereIF(enumviedoType.HasValue, x => x.ViedoType == enumviedoType)
                .WhereIF(!string.IsNullOrWhiteSpace(dto.CookieId),x=>x.CookieId==dto.CookieId)
                .WhereIF(dto.ViedoType == "4", x => x.IsMergeVideo == 1);


            var totalCount = await where.CountAsync();
            List<DouyinVideo> list = new List<DouyinVideo>();
            if (string.IsNullOrWhiteSpace(dto.SortField))
                list = await where.OrderByDescending(x => x.SyncTime).Skip((dto.PageIndex - 1) * dto.PageSize).Take(dto.PageSize).ToListAsync();
            else
            {

                list = await where.OrderBy($"{dto.SortField} {dto.SortOrder}").Skip((dto.PageIndex - 1) * dto.PageSize).Take(dto.PageSize).ToListAsync();
            }
            if (list.Any())
            {
                var users = await this.Db.Queryable<DouyinCookie>().ToListAsync();
                foreach (var item in list)
                {
                    var user = users.FirstOrDefault(x => x.Id == item.CookieId);
                    if (user != null)
                    {
                        item.DyUser = user.UserName;
                    }
                }
            }
            return (list, totalCount);
        }

        public async Task<(List<DouyinVideo> list, int totalCount)> GetAuthorVideosPagedAsync(
            string authorId,
            string authorName,
            int pageIndex,
            int pageSize,
            string title = null,
            string tag1 = null)
        {
            var query = BuildAuthorVideoQuery(authorId, authorName);
            if (query == null) return (new List<DouyinVideo>(), 0);

            query = query
                .WhereIF(!string.IsNullOrWhiteSpace(title), x => x.VideoTitle.Contains(title))
                .WhereIF(!string.IsNullOrWhiteSpace(tag1), x => x.Tag1 == tag1);

            var totalCount = await query.CountAsync();
            var list = await query
                .OrderBy(x => x.CreateTime, OrderByType.Desc)
                .OrderBy(x => x.SyncTime, OrderByType.Desc)
                .OrderBy(x => x.Id, OrderByType.Desc)
                .Skip((pageIndex - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();
            return (list, totalCount);
        }

        public async Task<List<AuthorVideoTagDto>> GetAuthorVideoTagsAsync(string authorId, string authorName)
        {
            var query = BuildAuthorVideoQuery(authorId, authorName);
            if (query == null) return new List<AuthorVideoTagDto>();

            var grouped = await query
                .Where(x => x.Tag1 != null && x.Tag1 != "")
                .GroupBy(x => x.Tag1)
                .Select(x => new { Name = x.Tag1, Count = SqlFunc.AggregateCount(x.Id) })
                .ToListAsync();

            return grouped
                .Select(x => new AuthorVideoTagDto
                {
                    Name = x.Name,
                    Count = x.Count
                })
                .OrderBy(x => x.Name)
                .ToList();
        }

        /// <summary>
        /// 「我的抖音」信息流：只返回本地有视频文件、可以直接播放的记录
        /// </summary>
        public async Task<(List<DouyinVideo> list, int totalCount)> GetFeedPagedAsync(DouyinFeedRequestDto dto)
        {
            var skip = (dto.PageIndex - 1) * dto.PageSize;

            if (string.Equals(dto.Order, "random", StringComparison.OrdinalIgnoreCase))
            {
                // 随机顺序必须在所有分页请求间保持一致：只取 Id 后用固定种子洗牌，再按页截取。
                // 不依赖数据库随机函数，也避免每页重新洗牌导致重复/漏项。
                var allIds = await BuildFeedQuery(dto)
                    .OrderBy(x => x.Id, OrderByType.Asc)
                    .Select(x => x.Id)
                    .ToListAsync();
                var shuffledIds = DouyinFeedTypes.Shuffle(allIds, dto.Seed);
                var pageIds = shuffledIds.Skip(skip).Take(dto.PageSize).ToList();
                if (pageIds.Count == 0)
                    return (new List<DouyinVideo>(), allIds.Count);

                var rows = await GetByIds(pageIds);
                var byId = rows.ToDictionary(x => x.Id);
                var ordered = pageIds.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
                return (ordered, allIds.Count);
            }

            var query = BuildFeedQuery(dto);
            var totalCount = await query.CountAsync();
            query = string.Equals(dto.Order, "publish", StringComparison.OrdinalIgnoreCase)
                ? query.OrderBy(x => x.CreateTime, OrderByType.Desc).OrderBy(x => x.Id, OrderByType.Desc)
                : query.OrderBy(x => x.SyncTime, OrderByType.Desc).OrderBy(x => x.Id, OrderByType.Desc);
            var list = await query.Skip(skip).Take(dto.PageSize).ToListAsync();
            return (list, totalCount);
        }

        /// <summary>「刷视频 / 随机复习」用：返回当前范围下所有可播放视频的 Id（顺序固定）。</summary>
        public async Task<List<string>> GetFeedIdsAsync(DouyinFeedRequestDto dto)
        {
            // 随机复习按发布时间从早到晚排队：先复习时间最久的视频。
            return await BuildFeedQuery(dto)
                .OrderBy(x => x.CreateTime, OrderByType.Asc)
                .OrderBy(x => x.Id, OrderByType.Asc)
                .Select(x => x.Id)
                .ToListAsync();
        }

        /// <summary>
        /// 各类型可播放视频的数量
        /// </summary>
        public async Task<Dictionary<VideoTypeEnum, int>> GetFeedTypeCountsAsync(string cookieId, string authorId = null)
        {
            var result = new Dictionary<VideoTypeEnum, int>();
            foreach (var type in new[] { DouyinFeedTypes.Favorite, DouyinFeedTypes.Follow, DouyinFeedTypes.Collect, DouyinFeedTypes.Mix, DouyinFeedTypes.Series })
            {
                // Exists 不会放大主表行数，Count 在数据库执行；不再读取全部视频和分类关联到内存去重。
                var count = await BuildFeedQuery(new DouyinFeedRequestDto
                {
                    CookieId = cookieId,
                    AuthorId = authorId,
                    Type = type
                }).CountAsync();
                if (count > 0 && DouyinFeedTypes.ToVideoTypes(type)?.FirstOrDefault() is VideoTypeEnum primaryType)
                    result[primaryType] = count;
            }
            return result;
        }

        public Task<int> GetFeedTotalCountAsync(string cookieId, string authorId = null)
        {
            return BuildFeedQuery(new DouyinFeedRequestDto { CookieId = cookieId, AuthorId = authorId }).CountAsync();
        }

        public async Task<int> GetFeedAuthorCountAsync(string cookieId)
        {
            return await BuildFeedQuery(new DouyinFeedRequestDto { CookieId = cookieId })
                .Where(x => x.AuthorId != null && x.AuthorId != "")
                .Select(x => x.AuthorId)
                .Distinct()
                .CountAsync();
        }

        /// <summary>抖音关注表中的实际关注数量；IsNoFollowed 是手动添加博主，不计入抖音关注总数。</summary>
        public async Task<int> GetFollowAuthorCountAsync(string cookieId)
        {
            return await Db.Queryable<DouyinFollowed>()
                .Where(x => !x.IsNoFollowed)
                .WhereIF(!string.IsNullOrWhiteSpace(cookieId), f =>
                    SqlFunc.Subqueryable<DouyinCookie>()
                        .Where(c => c.Id == cookieId && c.MyUserId == f.mySelfId)
                        .Any())
                .CountAsync();
        }

        /// <summary>
        /// 按博主汇总并在数据库完成搜索、排序和分页，避免博主较多时把整组结果加载到内存。
        /// </summary>
        public async Task<(List<DouyinFeedAuthorDto> List, int Total)> GetFeedAuthorsPageAsync(
            string cookieId, string keyword, string order, int pageIndex, int pageSize,
            string type = null, string collectionId = null)
        {
            keyword = keyword?.Trim();
            Expression<Func<DouyinVideo, bool>> predicate = x => false;
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                // 兼容早期 AuthorId 为空、只有作者名的记录，并匹配昵称或抖音号。
                foreach (var field in new Expression<Func<DouyinVideo, string>>[]
                {
                    x => x.Author,
                    x => x.AuthorId,
                    x => x.DyUserId
                })
                {
                    var parameter = field.Parameters[0];
                    var contains = Expression.Call(
                        Expression.Coalesce(field.Body, Expression.Constant(string.Empty)),
                        typeof(string).GetMethod(nameof(string.Contains), new[] { typeof(string) }),
                        Expression.Constant(keyword));
                    predicate = Expression.Lambda<Func<DouyinVideo, bool>>(
                        Expression.OrElse(predicate.Body, contains), parameter);
                }
            }

            var query = BuildFeedQuery(new DouyinFeedRequestDto
                {
                    CookieId = cookieId,
                    Type = type,
                    CollectionId = collectionId
                })
                .Where(x => x.AuthorId != null && x.AuthorId != "")
                .WhereIF(predicate.Body is not ConstantExpression { Value: false }, predicate)
                .GroupBy(x => x.AuthorId)
                .Select(x => new DouyinFeedAuthorDto
                {
                    AuthorId = x.AuthorId,
                    Name = SqlFunc.AggregateMax(x.Author),
                    Count = SqlFunc.AggregateCount(x.Id),
                    LatestSyncTime = SqlFunc.AggregateMax(x.SyncTime),
                    LatestCreateTime = SqlFunc.AggregateMax(x.CreateTime),
                    SampleVideoId = SqlFunc.AggregateMax(x.Id)
                });
            query = (order ?? string.Empty).ToLowerInvariant() switch
            {
                "latest" => query.OrderBy(x => x.LatestSyncTime, OrderByType.Desc)
                    .OrderBy(x => x.LatestCreateTime, OrderByType.Desc).OrderBy(x => x.AuthorId),
                "name" => query.OrderBy(x => x.Name).OrderBy(x => x.AuthorId),
                _ => query.OrderBy(x => x.Count, OrderByType.Desc).OrderBy(x => x.AuthorId)
            };
            RefAsync<int> total = 0;
            var list = await query.ToPageListAsync(pageIndex, pageSize, total);
            return (list, total.Value);
        }

        public async Task<List<DouyinCollectionCardDto>> GetCollectionCardsAsync(string cookieId)
        {
            var rows = await BuildFeedQuery(new DouyinFeedRequestDto { CookieId = cookieId })
                .Where(x => x.ViedoType == VideoTypeEnum.dy_collects || x.ViedoType == VideoTypeEnum.dy_custom_collect)
                .OrderBy(x => x.SyncTime, OrderByType.Desc)
                .Select(x => new DouyinVideo { Id = x.Id, CateId = x.CateId, CateXId = x.CateXId, ViedoType = x.ViedoType })
                .ToListAsync();
            var categories = await Db.Queryable<DouyinCollectCate>()
                .Where(x => x.CateType == VideoTypeEnum.dy_custom_collect)
                .WhereIF(!string.IsNullOrWhiteSpace(cookieId), x => x.CookieId == cookieId)
                .ToListAsync();

            string RowKey(DouyinVideo row)
            {
                if (row.ViedoType == VideoTypeEnum.dy_collects) return "default";
                if (!string.IsNullOrWhiteSpace((string)row.CateXId)) return (string)row.CateXId;
                if (!string.IsNullOrWhiteSpace((string)row.CateId)) return (string)row.CateId;
                return "ungrouped";
            }

            var names = new Dictionary<string, string>();
            foreach (var category in categories)
            {
                var key = !string.IsNullOrWhiteSpace(category.XId) ? category.XId : category.Id;
                if (!string.IsNullOrWhiteSpace(key)) names[key] = category.Name;
            }

            var groups = rows.GroupBy(x => RowKey(x)).ToDictionary(x => x.Key, x => x.ToList());
            foreach (var key in names.Keys)
                if (!groups.ContainsKey(key)) groups[key] = new List<DouyinVideo>();

            return groups.Select(group => new DouyinCollectionCardDto
            {
                Id = group.Key,
                Name = group.Key == "default" ? "默认收藏夹" :
                    group.Key == "ungrouped" ? "未分组收藏" :
                    names.TryGetValue(group.Key, out var name) ? name : "收藏夹",
                Count = group.Value.Count,
                CoverIds = group.Value.Select(x => x.Id).Where(x => !string.IsNullOrWhiteSpace(x)).Take(6).ToList()
            })
            .OrderByDescending(x => x.Count)
            .ThenBy(x => x.Name)
            .ToList();
        }

        private ISugarQueryable<DouyinVideo> BuildFeedQuery(DouyinFeedRequestDto dto)
        {
            // 一个分类最多对应两种视频类型（收藏 = 默认收藏夹 + 自定义收藏夹）
            var types = DouyinFeedTypes.ToVideoTypes(dto.Type);
            var firstType = types?[0] ?? default;
            var secondType = types != null && types.Length > 1 ? types[1] : firstType;
            var filterTypes = types != null;
            var tag = dto.Tag?.Trim();
            var uncategorized = tag == "未分类";
            var collectionId = string.IsNullOrWhiteSpace(dto.CollectionId) ? null : dto.CollectionId.Trim();
            return Db.Queryable<DouyinVideo>()
                // 只下载了图片或音频的记录没有视频文件，播放不了
                .Where(x => x.VideoSavePath != null && x.VideoSavePath.EndsWith(".mp4"))
                // 同一作品允许同时属于喜欢/收藏/关注/合集/短剧：主类型或分类关联命中任一都显示
                .WhereIF(filterTypes, x => x.ViedoType == firstType || x.ViedoType == secondType
                    || SqlFunc.Subqueryable<DouyinVideoCategory>()
                        .Where(c => c.VideoId == x.Id && (c.Type == firstType || c.Type == secondType)).Any())
                .WhereIF(uncategorized, x => x.Tag1 == null || x.Tag1 == "")
                .WhereIF(!uncategorized && !string.IsNullOrWhiteSpace(tag), x => x.Tag1 == tag)
                .WhereIF(!string.IsNullOrWhiteSpace(dto.CookieId), x => x.CookieId == dto.CookieId)
                .WhereIF(!string.IsNullOrWhiteSpace(dto.AuthorId), x => x.AuthorId == dto.AuthorId)
                .WhereIF(collectionId == "default", x => x.ViedoType == VideoTypeEnum.dy_collects
                    || SqlFunc.Subqueryable<DouyinVideoCategory>()
                        .Where(c => c.VideoId == x.Id && c.Type == VideoTypeEnum.dy_collects).Any())
                .WhereIF(collectionId == "ungrouped", x => (x.ViedoType == VideoTypeEnum.dy_custom_collect
                        && (x.CateXId == null || x.CateXId == "") && (x.CateId == null || x.CateId == ""))
                    || SqlFunc.Subqueryable<DouyinVideoCategory>()
                        .Where(c => c.VideoId == x.Id && c.Type == VideoTypeEnum.dy_custom_collect
                            && (c.CateXId == null || c.CateXId == "") && (c.CateId == null || c.CateId == "")).Any())
                .WhereIF(!string.IsNullOrWhiteSpace(collectionId) && collectionId != "default" && collectionId != "ungrouped",
                    x => x.CateXId == collectionId || x.CateId == collectionId
                        || SqlFunc.Subqueryable<DouyinVideoCategory>()
                            .Where(c => c.VideoId == x.Id && (c.CateXId == collectionId || c.CateId == collectionId)).Any())
                .WhereIF(!string.IsNullOrWhiteSpace(dto.Keyword),
                    x => x.VideoTitle.Contains(dto.Keyword) || x.Author.Contains(dto.Keyword));
            // 关注分类只按视频自身的分类关联展示；OpenSync 仅控制后续是否继续翻页下载，
            // 不能因为关闭同步、手动添加或 Cookie 主键与抖音 UID 不同而隐藏历史视频。
        }

        private ISugarQueryable<DouyinVideo> BuildAuthorVideoQuery(string authorId, string authorName)
        {
            var query = Db.Queryable<DouyinVideo>();
            if (!string.IsNullOrWhiteSpace(authorId))
                query = query.Where(x => x.AuthorId == authorId);
            else if (!string.IsNullOrWhiteSpace(authorName))
                query = query.Where(x => x.Author == authorName);
            else
                return null;

            return query;
        }

        private static void GetDateBetween(List<string> dates, out DateTime? start, out DateTime? end)
        {
            start = null;
            end = null;
            if (dates != null && dates.Count == 2)
            {
                start = Convert.ToDateTime(dates[0]);
                end = Convert.ToDateTime(dates[1]);
            }
            else if (dates != null && dates.Count == 1)
            {
                start = Convert.ToDateTime(dates[0]);
            }
        }


        /// <summary>
        /// 对于重复标题进行处理
        /// </summary>
        /// <param name="AuthorId"></param>
        /// <param name="ViedoNameSimplify"></param>
        /// <returns></returns>
        public (string, string) GetUperLastViedoFileName(string AuthorId, string ViedoNameSimplify)
        {

            var video = this.Db.Queryable<DouyinVideo>().Where(x => x.AuthorId == AuthorId && x.ViedoType == VideoTypeEnum.dy_follows)
                 .Where(x => x.VideoTitleSimplify == ViedoNameSimplify)
                 .OrderByDescending(x => x.CreateTime).First();

            if (video != null)
            {
                if (string.IsNullOrWhiteSpace(video.VideoTitleSimplifyPrefix))
                {
                    return (ViedoNameSimplify, "001");
                }

                else
                {
                    //VideoTitleSimplifyPrefix的规则是从001开始
                    var prefixNumber = video.VideoTitleSimplifyPrefix.TrimEnd('-');
                    if (int.TryParse(prefixNumber, out int number))
                    {
                        number += 1;
                        return (ViedoNameSimplify, number.ToString("D3"));
                    }
                    else
                    {
                        return (ViedoNameSimplify, "001");
                    }
                }
            }
            else
            {
                return (ViedoNameSimplify, "");
            }
        }

        /// <summary>
        /// 根据视频ID列表获取视频信息
        /// </summary>
        /// <param name="ids"></param>
        /// <returns></returns>
        public async Task<List<DouyinVideo>> GetByIds(List<string> ids)
        {
            // 使用 Queryable 方法构建查询
            return await this.Db.Queryable<DouyinVideo>()
                .Where(x => ids.Contains(x.Id))
                .ToListAsync();
        }

        /// <summary>
        /// 记录要重新下载的视频
        /// </summary>
        /// <param name="downs"></param>
        /// <returns></returns>
        public bool InsertReDowns(List<DouyinReDownload> downs)
        {
            if (downs != null)
            {
                return Db.Insertable(downs).ExecuteCommand() > 0;

            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 更新视频重新下载状态
        /// </summary>
        /// <param name="videoId">视频ID（对应ViedoReDown.Id）</param>
        /// <param name="status">状态值（1时会同步更新下载时间）</param>
        /// <returns>是否更新成功（影响行数>0）</returns>
        public async Task<bool> UpdateReDownStatus(string videoId, int status)
        {
            // 校验必填参数（避免无效数据库操作）
            if (string.IsNullOrWhiteSpace(videoId))
            {
                Serilog.Log.Error("更新重新下载状态失败：videoId为空");
                return false;
            }

            // 构建更新条件（统一Where条件，避免重复代码）
            var updateable = Db.Updateable<DouyinReDownload>()
                .Where(it => it.Id == videoId)
                .SetColumns(it => new DouyinReDownload
                {
                    Status = status,
                    UpdateTime = DateTime.Now
                });

            if (status == 1)
            {
                updateable = updateable.SetColumns(it => it.DownTime == DateTime.Now);

            }
            int affectedRows = await updateable.ExecuteCommandAsync();

            // 可选：记录更新结果日志
            if (affectedRows <= 0)
            {
                Serilog.Log.Information("更新重新下载状态无匹配数据：videoId={0}, status={1}", videoId, status);
            }

            return affectedRows > 0;
        }

        /// <summary>
        /// 
        /// </summary>
        /// <returns></returns>
        public async Task<List<DouyinReDownload>> GetViedoReDowns()
        {
            return await this.Db.Queryable<DouyinReDownload>()
                .Where(x => x.Status == 0 || x.Status == 2)
                .ToListAsync();
        }
    }
}

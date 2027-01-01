namespace dy.net.model.dto
{
    public class DouyinCloudListStatsDto
    {
        /// <summary>抖音端当前清单总数</summary>
        public int CloudTotal { get; set; }
        /// <summary>本地已下载的数量（按 AwemeId 匹配）</summary>
        public int Downloaded { get; set; }
        public int NotDownloaded { get; set; }
        /// <summary>关注清单额外返回本地已下载的关注视频条数</summary>
        public int LocalVideoCount { get; set; }
        public string Error { get; set; }
        public List<DouyinCloudMissingVideoDto> MissingVideos { get; set; } = new();
    }

    public class DouyinCloudStaleVideoDto
    {
        public string Id { get; set; }
        public string AwemeId { get; set; }
        public string Title { get; set; }
        public string Author { get; set; }
        public string AuthorId { get; set; }
        public string Type { get; set; }
        public string TypeName { get; set; }
        public DateTime CreateTime { get; set; }
        public DateTime SyncTime { get; set; }
    }

    public class DouyinCloudMissingVideoDto
    {
        public string AwemeId { get; set; }
        public string Title { get; set; }
        public string Author { get; set; }
        public string Type { get; set; }
        public string TypeName { get; set; }
        public string Reason { get; set; }
    }

    public class DouyinCloudOverviewDto
    {
        public string AccountId { get; set; }
        public string AccountName { get; set; }
        public DouyinCloudListStatsDto Favorite { get; set; } = new();
        public DouyinCloudListStatsDto Collect { get; set; } = new();
        /// <summary>关注下载进度：抖音端按关注博主数，下载数按已同步到本地的关注博主数</summary>
        public DouyinCloudListStatsDto Follow { get; set; } = new();
        /// <summary>合集下载进度：抖音端按合集总集数，下载数按本地已有文件的合集剧集数（跨分类去重）</summary>
        public DouyinCloudListStatsDto Mix { get; set; } = new();
        /// <summary>短剧下载进度：抖音端按短剧总集数，下载数按本地已有文件的短剧剧集数（跨分类去重）</summary>
        public DouyinCloudListStatsDto Series { get; set; } = new();
        /// <summary>抖音清单里存在、但本地尚未下载的作品明细，并标注原因（如命中黑名单关键词）</summary>
        public List<DouyinCloudMissingVideoDto> MissingVideos { get; set; } = new();
        /// <summary>本地已下载、但抖音端已经取消喜欢 / 取消收藏 / 取关作者的视频</summary>
        public List<DouyinCloudStaleVideoDto> StaleVideos { get; set; } = new();
        public int StaleFavorite { get; set; }
        public int StaleCollect { get; set; }
        public int StaleFollow { get; set; }
        public int FollowingTotal { get; set; }
        public DateTime FetchedAt { get; set; }
        public string Warning { get; set; }
    }

    public class DouyinBackfillResetRequestDto
    {
        public string CookieId { get; set; }
        public string Type { get; set; } = "collect";
    }

    public class DouyinReviewStartRequestDto
    {
        public string CookieId { get; set; }
        public string AuthorId { get; set; }
        /// <summary>收藏夹/合集 Id；配合 Type=collect/mix 使用。</summary>
        public string CollectionId { get; set; }
        /// <summary>当前复习分类：collect/favorite/follow/mix/series；为空表示全部视频。</summary>
        public string Type { get; set; }
        /// <summary>搜索关键词；复习范围跟随当前列表搜索条件。</summary>
        public string Keyword { get; set; }
        /// <summary>true 时重新打乱开始新一轮</summary>
        public bool NewCycle { get; set; }
        public int Limit { get; set; } = 30;
    }

    public class DouyinReviewMoreRequestDto
    {
        public string CookieId { get; set; }
        public string AuthorId { get; set; }
        public string CollectionId { get; set; }
        public string Type { get; set; }
        public string Keyword { get; set; }
        public int Offset { get; set; }
        public int Limit { get; set; } = 30;
    }

    public class DouyinReviewProgressRequestDto
    {
        public string CookieId { get; set; }
        public string AuthorId { get; set; }
        public string Type { get; set; }
        public string CollectionId { get; set; }
        public string Keyword { get; set; }
        public string VideoId { get; set; }
        /// <summary>该视频在复习队列中的全局下标</summary>
        public int Index { get; set; }
        public double PositionSeconds { get; set; }
        public double DurationSeconds { get; set; }
    }

    public class DouyinReviewStatusDto
    {
        public int Total { get; set; }
        public int CurrentIndex { get; set; }
        public int ReviewedCount { get; set; }
        public string CurrentVideoId { get; set; }
        public double PositionSeconds { get; set; }
        public int Cycle { get; set; }
    }

    public class DouyinReviewStartResultDto : DouyinReviewStatusDto
    {
        public List<DouyinFeedItemDto> Items { get; set; } = new();
        public int StartIndex { get; set; }
        public double StartTime { get; set; }
        public bool HasMore { get; set; }
    }

    public class DouyinReviewMoreResultDto
    {
        public List<DouyinFeedItemDto> Items { get; set; } = new();
        public int Total { get; set; }
        public int Offset { get; set; }
        public bool HasMore { get; set; }
    }
}

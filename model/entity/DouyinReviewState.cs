using SqlSugar;

namespace dy.net.model.entity
{
    /// <summary>
    /// 「刷视频 / 随机复习」的持久化进度：每个账号/博主/分类保存一份打乱后的复习队列与上次看到的位置。
    /// </summary>
    [SugarTable(TableName = "dy_review_state")]
    public class DouyinReviewState
    {
        [SugarColumn(IsPrimaryKey = true, Length = 400)]
        public string Id { get; set; }

        [SugarColumn(Length = 200, IsNullable = true)]
        public string CookieId { get; set; }

        [SugarColumn(Length = 200, IsNullable = true)]
        public string AuthorId { get; set; }

        [SugarColumn(Length = 80, IsNullable = true)]
        public string Type { get; set; }

        /// <summary>当前一轮的随机复习顺序（JSON 字符串数组，元素为本地视频 Id）</summary>
        [SugarColumn(ColumnDataType = "TEXT", IsNullable = true)]
        public string QueueIds { get; set; }

        public int CurrentIndex { get; set; }

        [SugarColumn(Length = 200, IsNullable = true)]
        public string CurrentVideoId { get; set; }

        public double PositionSeconds { get; set; }

        public int Cycle { get; set; }

        public DateTime UpdatedAt { get; set; }
    }
}

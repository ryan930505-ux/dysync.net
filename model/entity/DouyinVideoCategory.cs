using dy.net.model.dto;
using SqlSugar;

namespace dy.net.model.entity
{
    /// <summary>
    /// 同一个作品可以同时属于喜欢、收藏、合集、短剧、关注等多个分类；磁盘上只保留一条视频记录和一个视频文件。
    /// 这里保存作品与各分类的关联，刷视频/同步记录按分类展示时读取这些关联。
    /// </summary>
    [SugarTable(TableName = "dy_video_category")]
    [SugarIndex("idx_dy_video_category_video", nameof(VideoId), OrderByType.Asc)]
    [SugarIndex("idx_dy_video_category_type", nameof(Type), OrderByType.Asc, nameof(VideoId), OrderByType.Asc)]
    [SugarIndex("idx_dy_video_category_aweme", nameof(AwemeId), OrderByType.Asc)]
    public class DouyinVideoCategory
    {
        [SugarColumn(IsPrimaryKey = true)]
        public string Id { get; set; }

        [SugarColumn(Length = 100, IsNullable = false)]
        public string VideoId { get; set; }

        [SugarColumn(Length = 200, IsNullable = true)]
        public string AwemeId { get; set; }

        [SugarColumn(Length = 200, IsNullable = true)]
        public string CookieId { get; set; }

        public VideoTypeEnum Type { get; set; }

        [SugarColumn(Length = 100, IsNullable = true)]
        public string CateId { get; set; }

        [SugarColumn(Length = 100, IsNullable = true)]
        public string CateXId { get; set; }

        public DateTime UpdatedAt { get; set; }
    }
}

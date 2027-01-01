using SqlSugar;

namespace dy.net.model.entity
{
    [SugarTable("dy_live_room")]
    public class DouyinLiveRoom
    {
        [SugarColumn(IsPrimaryKey = true, Length = 32)]
        public string Id { get; set; }
        /// <summary>直播间号（live.douyin.com/后面的数字或短号）</summary>
        [SugarColumn(Length = 100)]
        public string RoomId { get; set; }
        [SugarColumn(Length = 500, IsNullable = true)]
        public string SourceUrl { get; set; }
        /// <summary>按博主监控时的 sec_uid（无需关注该博主）</summary>
        [SugarColumn(Length = 300, IsNullable = true)]
        public string SecUid { get; set; }
        /// <summary>博主数字 uid</summary>
        [SugarColumn(Length = 80, IsNullable = true)]
        public string Uid { get; set; }
        /// <summary>博主抖音号</summary>
        [SugarColumn(Length = 120, IsNullable = true)]
        public string UniqueId { get; set; }
        [SugarColumn(Length = 200, IsNullable = true)]
        public string AnchorName { get; set; }
        [SugarColumn(Length = 500, IsNullable = true)]
        public string Title { get; set; }
        [SugarColumn(ColumnDataType = "TEXT", IsNullable = true)]
        public string CoverUrl { get; set; }
        [SugarColumn(ColumnDataType = "TEXT", IsNullable = true)]
        public string AvatarUrl { get; set; }
        public bool Enabled { get; set; } = true;
        public bool AutoRecord { get; set; } = true;
        /// <summary>idle / live / recording / error / offline</summary>
        [SugarColumn(Length = 20, IsNullable = true)]
        public string Status { get; set; } = "idle";
        [SugarColumn(IsNullable = true)]
        public DateTime? LastCheckAt { get; set; }
        [SugarColumn(IsNullable = true)]
        public DateTime? LastLiveAt { get; set; }
        [SugarColumn(IsNullable = true)]
        public DateTime? LastRecordAt { get; set; }
        [SugarColumn(Length = 500, IsNullable = true)]
        public string LastError { get; set; }
        public DateTime CreatedAt { get; set; }
    }
}

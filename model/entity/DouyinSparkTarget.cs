using SqlSugar;

namespace dy.net.model.entity
{
    [SugarTable("dy_spark_target")]
    [SqlSugar.SugarIndex("idx_spark_target_cookie", nameof(CookieId), OrderByType.Asc)]
    public class DouyinSparkTarget
    {
        [SugarColumn(IsPrimaryKey = true, Length = 32)]
        public string Id { get; set; }
        [SugarColumn(Length = 32)]
        public string CookieId { get; set; }
        /// <summary>聊天列表里显示的好友昵称或备注名</summary>
        [SugarColumn(Length = 200)]
        public string FriendName { get; set; }
        public bool Enabled { get; set; } = true;
        [SugarColumn(Length = 10, IsNullable = true)]
        public string LastSentDate { get; set; }
        [SugarColumn(Length = 10, IsNullable = true)]
        public string LastAttemptDate { get; set; }
        /// <summary>pending / running / success / failed / skipped</summary>
        [SugarColumn(Length = 20, IsNullable = true)]
        public string LastStatus { get; set; } = "pending";
        [SugarColumn(ColumnDataType = "TEXT", IsNullable = true)]
        public string LastMessage { get; set; }
        [SugarColumn(Length = 500, IsNullable = true)]
        public string LastError { get; set; }
        [SugarColumn(IsNullable = true)]
        public DateTime? LastAttemptAt { get; set; }
        public DateTime CreatedAt { get; set; }
    }
}

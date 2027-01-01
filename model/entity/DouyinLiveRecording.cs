using SqlSugar;

namespace dy.net.model.entity
{
    [SugarTable("dy_live_recording")]
    [SqlSugar.SugarIndex("idx_live_recording_started", nameof(StartedAt), OrderByType.Desc)]
    public class DouyinLiveRecording
    {
        [SugarColumn(IsPrimaryKey = true, Length = 32)]
        public string Id { get; set; }
        [SugarColumn(Length = 32)]
        public string RoomDbId { get; set; }
        [SugarColumn(Length = 100)]
        public string RoomId { get; set; }
        [SugarColumn(Length = 200, IsNullable = true)]
        public string AnchorName { get; set; }
        [SugarColumn(Length = 500, IsNullable = true)]
        public string Title { get; set; }
        [SugarColumn(ColumnDataType = "TEXT", IsNullable = true)]
        public string FilePath { get; set; }
        [SugarColumn(ColumnDataType = "TEXT", IsNullable = true)]
        public string Mp4Path { get; set; }
        [SugarColumn(Length = 30, IsNullable = true)]
        public string Quality { get; set; }
        /// <summary>recording / completed / stopped / failed / converted</summary>
        [SugarColumn(Length = 20)]
        public string Status { get; set; }
        public DateTime StartedAt { get; set; }
        [SugarColumn(IsNullable = true)]
        public DateTime? EndedAt { get; set; }
        public long FileSize { get; set; }
        [SugarColumn(Length = 500, IsNullable = true)]
        public string Error { get; set; }
    }
}

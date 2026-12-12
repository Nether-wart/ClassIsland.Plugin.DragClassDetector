using System.Globalization;
using Microsoft.Data.Sqlite;

namespace ClassIsland.Plugin.DragClassDetector.Storage;

/// <summary>一条拖堂记录。</summary>
public sealed class DragRecord
{
    public long Id { get; set; }
    public DateTime BellTime { get; set; }
    public DateTime? LastMatchTime { get; set; }
    public double DragSeconds { get; set; }
    public string SubjectName { get; set; } = "";
    public string TeacherId { get; set; } = "";
    public string TeacherName { get; set; } = "";
    public double PeakZ { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

/// <summary>拖堂记录的 SQLite 存储。数据库放在插件设置目录下。</summary>
public sealed class DragDatabase(string path)
{
    private string ConnectionString => $"Data Source={path}";

    public void Initialize()
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE IF NOT EXISTS drag_sessions (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                bell_time       TEXT    NOT NULL,
                last_match_time TEXT    NULL,
                drag_seconds    REAL    NOT NULL,
                subject_name    TEXT    NOT NULL DEFAULT '',
                teacher_id      TEXT    NOT NULL DEFAULT '',
                teacher_name    TEXT    NOT NULL DEFAULT '',
                peak_z          REAL    NOT NULL DEFAULT 0,
                created_at      TEXT    NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_drag_sessions_bell ON drag_sessions(bell_time);
            """;
        command.ExecuteNonQuery();
    }

    // 时间戳统一存 UTC ISO 字符串（以 Z 结尾），同列等宽，可直接按字典序比较
    private static string ToStorage(DateTime value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTime FromStorage(string value) =>
        DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToLocalTime();

    public long Insert(DragRecord record)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO drag_sessions
                (bell_time, last_match_time, drag_seconds, subject_name, teacher_id, teacher_name, peak_z, created_at)
            VALUES ($bell, $last, $drag, $subject, $tid, $tname, $peak, $created);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$bell", ToStorage(record.BellTime));
        command.Parameters.AddWithValue("$last",
            record.LastMatchTime is { } last ? ToStorage(last) : (object)DBNull.Value);
        command.Parameters.AddWithValue("$drag", record.DragSeconds);
        command.Parameters.AddWithValue("$subject", record.SubjectName);
        command.Parameters.AddWithValue("$tid", record.TeacherId);
        command.Parameters.AddWithValue("$tname", record.TeacherName);
        command.Parameters.AddWithValue("$peak", record.PeakZ);
        command.Parameters.AddWithValue("$created", ToStorage(record.CreatedAt));
        return Convert.ToInt64(command.ExecuteScalar());
    }

    /// <summary>档案重命名后同步历史记录里的老师名与 ID，避免排行榜分裂、后续再改名时漏掉旧记录。</summary>
    public void RenameTeacher(string oldTeacherId, string newTeacherId, string newName)
    {
        if (string.IsNullOrWhiteSpace(oldTeacherId)) return;
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "UPDATE drag_sessions SET teacher_id = $newId, teacher_name = $name WHERE teacher_id = $oldId;";
        command.Parameters.AddWithValue("$newId", newTeacherId);
        command.Parameters.AddWithValue("$name", newName);
        command.Parameters.AddWithValue("$oldId", oldTeacherId);
        command.ExecuteNonQuery();
    }

    /// <summary>按用户反馈修正某条记录的拖堂时长。</summary>
    public void UpdateDragSeconds(long id, double dragSeconds, DateTime? lastMatchTime)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE drag_sessions
            SET drag_seconds = $drag, last_match_time = $last
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$drag", dragSeconds);
        command.Parameters.AddWithValue("$last",
            lastMatchTime is { } last ? ToStorage(last) : (object)DBNull.Value);
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    public List<DragRecord> QueryRecent(int days = 30, int limit = 500)
    {
        var since = ToStorage(DateTime.Now.AddDays(-days));
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, bell_time, last_match_time, drag_seconds, subject_name, teacher_id, teacher_name, peak_z, created_at
            FROM drag_sessions
            WHERE bell_time >= $since
            ORDER BY bell_time DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$since", since);
        command.Parameters.AddWithValue("$limit", limit);

        var result = new List<DragRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new DragRecord
            {
                Id = reader.GetInt64(0),
                BellTime = FromStorage(reader.GetString(1)),
                LastMatchTime = reader.IsDBNull(2) ? null : FromStorage(reader.GetString(2)),
                DragSeconds = reader.GetDouble(3),
                SubjectName = reader.GetString(4),
                TeacherId = reader.GetString(5),
                TeacherName = reader.GetString(6),
                PeakZ = reader.GetDouble(7),
                CreatedAt = FromStorage(reader.GetString(8)),
            });
        }
        return result;
    }

    /// <summary>按老师聚合的排行榜。</summary>
    public List<(string Teacher, int Count, double TotalSeconds, double MaxSeconds)> RankingByTeacher(int days = 30)
    {
        var since = ToStorage(DateTime.Now.AddDays(-days));
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT teacher_name, COUNT(*), SUM(drag_seconds), MAX(drag_seconds)
            FROM drag_sessions
            WHERE bell_time >= $since AND teacher_name <> ''
            GROUP BY teacher_name
            ORDER BY SUM(drag_seconds) DESC;
            """;
        command.Parameters.AddWithValue("$since", since);

        var result = new List<(string, int, double, double)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add((reader.GetString(0), reader.GetInt32(1), reader.GetDouble(2), reader.GetDouble(3)));
        }
        return result;
    }
}


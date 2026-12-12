namespace ClassIsland.Plugin.DragClassDetector.Recognition;

/// <summary>
/// 老师声纹档案的目录级操作：枚举、重命名、删除。
/// </summary>
/// <remarks>
/// 档案文件名即档案 ID，由「姓名_学科」生成。重命名会改动文件名，
/// 因此调用方需要同步更新设置里的目标老师与历史记录中的老师名。
/// </remarks>
public static class TeacherProfileStore
{
    /// <summary>由姓名与学科生成档案 ID（同时用作文件名）。</summary>
    public static string BuildProfileId(string name, string? subject)
    {
        var raw = string.IsNullOrWhiteSpace(subject) ? name : $"{name}_{subject}";
        var id = string.Concat(raw.Trim().Where(c => !Path.GetInvalidFileNameChars().Contains(c)));
        return string.IsNullOrWhiteSpace(id) ? DateTime.Now.ToString("yyyyMMddHHmmss") : id;
    }

    /// <summary>列出所有档案（已回填 Id）。</summary>
    public static List<TeacherProfile> List()
    {
        var folder = PluginState.ProfilesFolder;
        if (!Directory.Exists(folder)) return [];

        var result = new List<TeacherProfile>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.json").OrderBy(f => f))
        {
            var profile = TeacherProfile.Load(file);
            if (profile == null) continue;
            profile.Id = Path.GetFileNameWithoutExtension(file);
            result.Add(profile);
        }
        return result;
    }

    public static TeacherProfile? Find(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var path = Path.Combine(PluginState.ProfilesFolder, id + ".json");
        if (!File.Exists(path)) return null;
        var profile = TeacherProfile.Load(path);
        if (profile != null) profile.Id = id;
        return profile;
    }

    /// <summary>删除档案文件。</summary>
    public static bool Delete(string id, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(id))
        {
            error = "未选择档案。";
            return false;
        }

        var path = Path.Combine(PluginState.ProfilesFolder, id + ".json");
        if (!File.Exists(path))
        {
            error = "档案不存在。";
            return false;
        }

        try
        {
            File.Delete(path);
            DeleteBackground(id);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 重命名档案（可同时修改学科）。若 ID 变化会重写文件名并删除旧文件。
    /// </summary>
    /// <param name="oldId">原档案 ID。</param>
    /// <param name="newName">新姓名。</param>
    /// <param name="newSubject">新学科，可为空。</param>
    /// <param name="newId">重命名后的档案 ID。</param>
    /// <param name="error">失败原因。</param>
    public static bool Rename(string oldId, string newName, string? newSubject, out string newId, out string error)
    {
        newId = oldId;
        error = "";

        var profile = Find(oldId);
        if (profile == null)
        {
            error = "档案不存在。";
            return false;
        }

        newName = newName?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(newName))
        {
            error = "姓名不能为空。";
            return false;
        }

        var targetId = BuildProfileId(newName, newSubject);
        var targetPath = Path.Combine(PluginState.ProfilesFolder, targetId + ".json");
        if (!string.Equals(targetId, oldId, StringComparison.Ordinal) && File.Exists(targetPath))
        {
            error = $"已存在同名档案：{targetId}";
            return false;
        }

        var oldPath = Path.Combine(PluginState.ProfilesFolder, oldId + ".json");
        try
        {
            profile.Id = targetId;
            profile.Name = newName;
            profile.Subject = newSubject?.Trim() ?? "";
            profile.Save(targetPath);

            if (!string.Equals(targetId, oldId, StringComparison.Ordinal) && File.Exists(oldPath))
                File.Delete(oldPath);

            // 背景集文件名带档案 ID，改名后必须一起迁移，否则累积的 AS-norm 样本会丢失并留下孤儿文件
            MigrateBackground(oldId, targetId);

            newId = targetId;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>档案改名后迁移背景集文件；目标位置若残留孤儿文件，以当前档案的背景集为准。</summary>
    public static void MigrateBackground(string oldId, string newId)
    {
        if (string.Equals(oldId, newId, StringComparison.OrdinalIgnoreCase)) return;

        try
        {
            var oldPath = PluginState.BackgroundPath(oldId);
            if (!File.Exists(oldPath)) return;
            File.Move(oldPath, PluginState.BackgroundPath(newId), overwrite: true);
        }
        catch
        {
            // 迁移失败不影响重命名本身；下次会话会按空背景集重新累积
        }
    }

    /// <summary>删除档案对应的背景集文件（文件不存在时忽略）。</summary>
    public static void DeleteBackground(string id)
    {
        try
        {
            var path = PluginState.BackgroundPath(id);
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 清理失败不影响档案删除；残留文件会在下次同名档案建立时被覆盖或沿用
        }
    }
}

namespace ClassIsland.Plugin.DragClassDetector.Storage;

/// <summary>
/// 原子写文件：先写同目录临时文件，再以替换语义落盘。
/// 这样即使进程在写入过程中被结束，也不会留下半截的 settings.json / background.bin。
/// </summary>
public static class AtomicFile
{
    public static void Write(string path, Action<Stream> write)
    {
        var full = Path.GetFullPath(path);
        var folder = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);

        var temp = full + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            write(stream);
            stream.Flush(true);
        }

        try
        {
            if (File.Exists(full)) File.Replace(temp, full, null);
            else File.Move(temp, full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 目标被占用等情况下退回覆盖写；内容此时已完整落在临时文件里
            File.Move(temp, full, true);
        }
    }
}

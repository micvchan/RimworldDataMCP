namespace RimworldDataServer.Tests;

/// <summary>测试用临时目录，创建/清理文件系统结构。</summary>
public sealed class TempFolder : IDisposable
{
    public TempFolder()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "rimworld-data-server-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string CreateDir(params string[] segments)
    {
        var dir = System.IO.Path.Combine(new[] { Path }.Concat(segments).ToArray());
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string CreateFile(string relativePath, string content)
    {
        var file = System.IO.Path.Combine(Path, relativePath);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        return file;
    }

    public string CreateFileIn(string dir, string fileName, string content)
    {
        var file = System.IO.Path.Combine(dir, fileName);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        return file;
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch { /* 清理失败可忽略 */ }
    }
}

using System.Collections.Concurrent;
using System.Formats.Tar;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace RimworldDataServer.Services;

/// <summary>
/// tar 语言包（&lt;Languages&gt;/&lt;语言名&gt;.tar，RimWorld 1.5+ 官方语言包格式）的读取工具。
/// tar 内条目以虚拟路径 &lt;tar绝对路径&gt;!/&lt;条目名&gt; 表示（Windows 真实路径不可能含字面 "!/"，判定安全）。
/// 使用 .NET 内置 System.Formats.Tar，不引入第三方依赖。读取/解析失败按空处理，不阻断构建。
/// </summary>
public static class TarLanguageContent
{
    /// <summary>虚拟条目路径分隔标记：&lt;tar绝对路径&gt;!/&lt;条目名&gt;。</summary>
    public const string EntrySeparator = "!/";

    /// <summary>是否为 tar 内条目的虚拟路径（含 "!/"）。</summary>
    public static bool IsTarEntryPath(string path)
        => !string.IsNullOrEmpty(path) && path.IndexOf(EntrySeparator, StringComparison.Ordinal) >= 0;

    /// <summary>虚拟路径中的 tar 文件绝对路径；非虚拟路径返回 null。</summary>
    public static string? TarPathOf(string path)
    {
        var sep = path.IndexOf(EntrySeparator, StringComparison.Ordinal);
        return sep >= 0 ? path[..sep] : null;
    }

    /// <summary>虚拟路径中的条目名（"Keyed/UI.xml" 等）；非虚拟路径返回原值。</summary>
    public static string EntryNameOf(string path)
    {
        var sep = path.IndexOf(EntrySeparator, StringComparison.Ordinal);
        return sep >= 0 ? path[(sep + EntrySeparator.Length)..] : path;
    }

    /// <summary>
    /// 枚举 tar 内全部 *.xml 条目（跳过目录条目），返回 (条目名, 数据长度)。
    /// 与真实目录「收集 Languages 下全部 xml」一致（含根级 LanguageInfo.xml 与 Strings/，即使只索引 Keyed/DefInjected）。
    /// 损坏/不可读 tar 返回空列表。
    /// </summary>
    public static List<(string Name, long Length)> EnumerateXmlEntries(string tarPath)
    {
        var result = new List<(string, long)>();
        try
        {
            using var stream = File.OpenRead(tarPath);
            using var reader = new TarReader(stream);
            TarEntry? entry;
            while ((entry = reader.GetNextEntry()) != null)
            {
                if (!IsRegularFile(entry)) continue;
                if (!entry.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) continue;
                result.Add((entry.Name, entry.Length));
            }
        }
        catch (IOException) { /* 读取失败按空处理 */ }
        catch (UnauthorizedAccessException) { /* 权限问题按空处理 */ }
        catch (InvalidDataException) { /* 损坏 tar 按空处理 */ }
        return result;
    }

    /// <summary>读取 tar 内单条目文本（LanguageInfo.xml 用）；条目缺失/读取失败返回 null。</summary>
    public static string? TryReadEntryText(string tarPath, string entryName)
    {
        try
        {
            using var stream = File.OpenRead(tarPath);
            using var reader = new TarReader(stream);
            TarEntry? entry;
            while ((entry = reader.GetNextEntry()) != null)
            {
                if (!IsRegularFile(entry)) continue;
                if (!string.Equals(entry.Name, entryName, StringComparison.OrdinalIgnoreCase)) continue;
                if (entry.DataStream is null) continue;
                using var sr = new StreamReader(entry.DataStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                return sr.ReadToEnd();
            }
        }
        catch (IOException) { /* 读取失败返回 null */ }
        catch (UnauthorizedAccessException) { /* 权限问题返回 null */ }
        catch (InvalidDataException) { /* 损坏 tar 返回 null */ }
        return null;
    }

    /// <summary>
    /// 打开 tar 一次，把 entryPaths 中命中的 xml 条目加载为 XDocument 写入 parsed（键 = 虚拟路径 &lt;tarPath&gt;!/&lt;条目名&gt;）。
    /// 损坏条目跳过（与现有「损坏 XML 跳过」语义一致）。
    /// </summary>
    public static void LoadXmlEntries(
        string tarPath, IReadOnlyCollection<string> entryPaths,
        ConcurrentDictionary<string, XDocument> parsed, LoadOptions options)
    {
        if (entryPaths.Count == 0) return;
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in entryPaths) expected.Add(EntryNameOf(path));

        try
        {
            using var stream = File.OpenRead(tarPath);
            using var reader = new TarReader(stream);
            TarEntry? entry;
            while ((entry = reader.GetNextEntry()) != null)
            {
                if (!IsRegularFile(entry)) continue;
                if (!expected.Contains(entry.Name)) continue;
                if (entry.DataStream is null) continue;
                var virtualPath = tarPath + EntrySeparator + entry.Name;
                try
                {
                    parsed[virtualPath] = XDocument.Load(entry.DataStream, options);
                }
                catch (XmlException) { /* 损坏 XML 跳过 */ }
            }
        }
        catch (IOException) { /* 读取失败跳过 */ }
        catch (UnauthorizedAccessException) { /* 权限问题跳过 */ }
        catch (InvalidDataException) { /* 损坏 tar 跳过 */ }
    }

    private static bool IsRegularFile(TarEntry entry)
        => entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile;
}

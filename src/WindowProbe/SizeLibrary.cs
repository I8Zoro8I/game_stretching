using System.Text.Json;

namespace WindowProbe;

/// <summary>Local output sizes. No window names, handles or screenshots are persisted.</summary>
public sealed class SizeLibrary
{
    readonly string path;
    bool damaged;
    public IReadOnlyList<Pixels> Items { get; private set; } = [];
    public string? Warning { get; private set; }
    public static readonly IReadOnlyList<Pixels> BuiltIns = Array.AsReadOnly(
        Pixels.Presets.Concat([new(1280, 720), new(1920, 1080), Thumbnail.Output])
            .OrderBy(p => p.Width).ThenBy(p => p.Height).ToArray());

    public SizeLibrary(string? filePath = null)
    {
        path = Path.GetFullPath(filePath ?? Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData), "GameStretching", "sizes.json"));
        try
        {
            var sizes = JsonSerializer.Deserialize<Pixels[]>(File.ReadAllBytes(path));
            if (sizes is null || sizes.Any(s => !s.Valid || BuiltIns.Contains(s)) ||
                sizes.Distinct().Count() != sizes.Length) throw new JsonException();
            Items = Array.AsReadOnly(sizes);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        catch (JsonException)
        {
            damaged = true;
            Warning = "自定义尺寸文件损坏，已载入默认值。下次保存会备份旧文件。";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Warning = "无法读取自定义尺寸。请检查文件权限后重新启动。";
            readOnly = true;
        }
    }

    readonly bool readOnly;
    public void Add(Pixels size)
    {
        if (!size.Valid) throw new InvalidOperationException("请输入有效尺寸。");
        if (BuiltIns.Contains(size) || Items.Contains(size)) throw new InvalidOperationException("这个尺寸已在列表中。");
        Save([.. Items, size]);
    }

    public void Remove(Pixels size)
    {
        if (!Items.Contains(size)) throw new InvalidOperationException("只能删除已保存的自定义尺寸。");
        Save(Items.Where(s => s != size).ToArray());
    }

    void Save(Pixels[] sizes)
    {
        if (readOnly) throw new InvalidOperationException(Warning);
        var temp = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(sizes,
                new JsonSerializerOptions { IgnoreReadOnlyProperties = true, WriteIndented = true }));
            if (damaged && File.Exists(path))
                File.Replace(temp, path, path + $".{Guid.NewGuid():N}.bak");
            else File.Move(temp, path, true);
            Items = Array.AsReadOnly(sizes);
            Warning = null;
            damaged = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("无法保存自定义尺寸，请检查本地目录权限和可用空间。", e);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}

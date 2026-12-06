using System.IO.Enumeration;
namespace RuleGo.Utils;

/// <summary>Pluggable file storage behind <see cref="Fs"/> (Go's fs.File). Failures are thrown as exceptions.</summary>
public interface IFileStorage
{
    string Name { get; }
    byte[] Get(string path);
    /// <summary>Writes the file, overwriting it and creating missing directories.</summary>
    void Save(string path, byte[] data);
    /// <summary>Appends to the file, creating it and missing directories.</summary>
    void SaveAppend(string path, byte[] data);
    /// <summary>Deletes the file; a missing file is an error.</summary>
    void Delete(string path);
    /// <summary>Recursively finds files whose name matches the pattern's last segment, in lexical order.</summary>
    List<string> GetFilePaths(string pattern, params string[] excluded);
    bool IsExist(string path);
    void CreateDirs(string path);
}

/// <summary>Local file system storage, the default.</summary>
public sealed class LocalFileStorage : IFileStorage
{
    public static readonly LocalFileStorage Default = new();

    public string Name => "default";

    public byte[] Get(string path) => File.ReadAllBytes(path);

    public void Save(string path, byte[] data)
    {
        CreateParent(path);
        File.WriteAllBytes(path, data);
    }

    public void SaveAppend(string path, byte[] data)
    {
        CreateParent(path);
        File.AppendAllBytes(path, data);
    }

    public void Delete(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path);
        else if (File.Exists(path)) File.Delete(path);
        else throw new FileNotFoundException($"remove {path}: no such file or directory", path);
    }

    public List<string> GetFilePaths(string pattern, params string[] excluded)
    {
        var dir = Path.GetDirectoryName(pattern) is { Length: > 0 } d ? d : pattern.StartsWith('/') ? "/" : ".";
        if (!Directory.Exists(dir)) throw new RuleGoException($"lstat {dir}: no such file or directory");
        var result = new List<string>();
        Walk(dir, Path.GetFileName(pattern), excluded, result);
        return result;
    }

    public bool IsExist(string path) => File.Exists(path) || Directory.Exists(path);

    public void CreateDirs(string path)
    {
        if (!IsExist(path)) Directory.CreateDirectory(path);
    }

    private static void CreateParent(string path)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
    }

    private static bool Match(string name, string pattern) => FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: false);

    private static void Walk(string dir, string file, string[] excluded, List<string> result)
    {
        foreach (var entry in Directory.GetFileSystemEntries(dir).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(entry);
            if (excluded.Any(x => Match(name, x))) continue;
            if (Directory.Exists(entry)) Walk(entry, file, excluded, result);
            else if (Match(name, file)) result.Add(entry);
        }
    }
}

/// <summary>File helpers used by the engine; they go through the replaceable <see cref="Storage"/>.</summary>
public static class Fs
{
    private static volatile IFileStorage _storage = LocalFileStorage.Default;

    public static IFileStorage Storage
    {
        get => _storage;
        set => _storage = value ?? throw new ArgumentNullException(nameof(value));
    }

    public static void Save(string path, byte[] data) => _storage.Save(path, data);

    public static void Append(string path, byte[] data) => _storage.SaveAppend(path, data);

    /// <summary>Returns the file content, or null when it cannot be read (Go's LoadFile ignores the error).</summary>
    public static byte[]? Load(string path)
    {
        try { return _storage.Get(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or RuleGoException) { return null; }
    }

    public static bool Exists(string path) => _storage.IsExist(path);

    public static void CreateDirs(string path) => _storage.CreateDirs(path);

    public static List<string> GetFilePaths(string pattern, params string[] excluded) => _storage.GetFilePaths(pattern, excluded);
}

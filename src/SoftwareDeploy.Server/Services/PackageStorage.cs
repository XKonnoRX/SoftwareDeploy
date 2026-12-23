using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SoftwareDeploy.Server.Services;

public sealed class PackageStorage
{
    public string Root { get; }

    public PackageStorage(string root)
    {
        Root = root;
        Directory.CreateDirectory(Root);
    }

    public string GetPath(string storedFileName) => Path.Combine(Root, Path.GetFileName(storedFileName));

    /// <summary>Сохраняет поток в хранилище, попутно считая SHA-256.</summary>
    public async Task<(string storedName, string sha256, long size)> SaveAsync(Stream source, string originalName, CancellationToken ct)
    {
        var ext = Path.GetExtension(originalName);
        if (ext.Length > 10) ext = "";
        var stored = Guid.NewGuid().ToString("N") + ext.ToLowerInvariant();
        var path = GetPath(stored);
        var tmp = path + ".upload";

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long size = 0;
        await using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
        {
            var buf = new byte[1 << 20];
            int n;
            while ((n = await source.ReadAsync(buf, ct)) > 0)
            {
                sha.AppendData(buf, 0, n);
                await fs.WriteAsync(buf.AsMemory(0, n), ct);
                size += n;
            }
        }
        File.Move(tmp, path);
        return (stored, Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant(), size);
    }

    public void Delete(string storedFileName)
    {
        if (string.IsNullOrEmpty(storedFileName)) return; // у правила удаления файла нет
        try { File.Delete(GetPath(storedFileName)); } catch (IOException) { }
    }
}

/// <summary>Читает свойства MSI (ProductCode, ProductVersion, ProductName) без установки.</summary>
public static class MsiReader
{
    public sealed record MsiInfo(string? ProductCode, string? ProductVersion, string? ProductName, string? Manufacturer);

    public static MsiInfo? TryRead(string path, ILogger log)
    {
        try
        {
            var rc = MsiOpenDatabase(path, IntPtr.Zero /* MSIDBOPEN_READONLY */, out var db);
            if (rc != 0) { log.LogWarning("MsiOpenDatabase вернул {Rc} для {Path}", rc, path); return null; }
            try
            {
                return new MsiInfo(
                    GetProperty(db, "ProductCode"),
                    GetProperty(db, "ProductVersion"),
                    GetProperty(db, "ProductName"),
                    GetProperty(db, "Manufacturer"));
            }
            finally { MsiCloseHandle(db); }
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Не удалось прочитать MSI {Path}", path);
            return null;
        }
    }

    private static string? GetProperty(IntPtr db, string name)
    {
        if (MsiDatabaseOpenView(db, $"SELECT `Value` FROM `Property` WHERE `Property`='{name}'", out var view) != 0) return null;
        try
        {
            if (MsiViewExecute(view, IntPtr.Zero) != 0) return null;
            if (MsiViewFetch(view, out var record) != 0) return null;
            try
            {
                uint len = 0;
                var sb = new StringBuilder(1);
                MsiRecordGetString(record, 1, sb, ref len); // узнаём длину
                len++;
                sb = new StringBuilder((int)len);
                return MsiRecordGetString(record, 1, sb, ref len) == 0 ? sb.ToString() : null;
            }
            finally { MsiCloseHandle(record); }
        }
        finally { MsiCloseHandle(view); }
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiOpenDatabase(string szDatabasePath, IntPtr szPersist, out IntPtr phDatabase);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiDatabaseOpenView(IntPtr hDatabase, string szQuery, out IntPtr phView);

    [DllImport("msi.dll")]
    private static extern uint MsiViewExecute(IntPtr hView, IntPtr hRecord);

    [DllImport("msi.dll")]
    private static extern uint MsiViewFetch(IntPtr hView, out IntPtr phRecord);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiRecordGetString(IntPtr hRecord, uint iField, StringBuilder szValueBuf, ref uint pcchValueBuf);

    [DllImport("msi.dll")]
    private static extern uint MsiCloseHandle(IntPtr hAny);
}

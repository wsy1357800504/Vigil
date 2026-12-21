using System.IO;
using System.IO.Compression;
using System.Text;
using Guanlan.Models;

namespace Guanlan.Services;

public sealed class ExportResult
{
    public string ZipPath { get; set; } = "";
    public int EventCount { get; set; }
    public int FileCount { get; set; }
    public int MissingCount { get; set; }
    public bool Encrypted { get; set; }
    public string Summary => $"已导出{(Encrypted ? "加密" : "")}证据包：{EventCount} 条记录、{FileCount} 个文件" + (MissingCount > 0 ? $"（{MissingCount} 个文件已缺失未打包）" : "") + " → " + ZipPath;
}

/// <summary>把事件记录及其截图/视频打包为 ZIP（含 UTF-8 BOM 的 CSV 事件清单）</summary>
public static class EvidenceExporter
{
    public static string ExportDir => AppPaths.ExportDir;

    public static ExportResult Export(IReadOnlyList<TriggerEvent> events, string label, string zipPrefix = "Guanlan Vigil证据包")
    {
        Directory.CreateDirectory(ExportDir);
        string safeLabel = AppPaths.SafeName(string.IsNullOrWhiteSpace(label) ? "全部任务" : label);
        string zipPath = AppPaths.UniqueFile(ExportDir, $"{zipPrefix}_{safeLabel}_{DateTime.Now:yyyyMMdd_HHmmss}", ".zip");
        return WriteZip(events, zipPath);
    }

    /// <summary>导出加密证据包（.glvpkg）：先用用户输入的打开密码经 PBKDF2 派生密钥，再用 AES-256-GCM 加密整个 ZIP</summary>
    public static ExportResult ExportEncrypted(IReadOnlyList<TriggerEvent> events, string label, string passphrase)
    {
        Directory.CreateDirectory(ExportDir);
        string safeLabel = AppPaths.SafeName(string.IsNullOrWhiteSpace(label) ? "全部任务" : label);
        string outPath = AppPaths.UniqueFile(ExportDir, $"加密证据包_{safeLabel}_{DateTime.Now:yyyyMMdd_HHmmss}", ".glvpkg");
        string tmpZip = Path.Combine(Path.GetTempPath(), "GuanlanVigil", "pkg_" + Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(tmpZip)!);
            var result = WriteZip(events, tmpZip);
            var zipBytes = File.ReadAllBytes(tmpZip);
            var salt = VaultCrypto.RandomBytes(VaultCrypto.SaltSize);
            var key = VaultCrypto.DeriveKey(passphrase, salt, VaultCrypto.DefaultIterations);
            var enc = VaultCrypto.EncryptBytes(zipBytes, key);
            using (var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(new byte[] { (byte)'G', (byte)'L', (byte)'P', (byte)'1' }, 0, 4);
                fs.Write(salt, 0, salt.Length);
                fs.Write(enc, 0, enc.Length);
            }
            result.ZipPath = outPath;
            result.Encrypted = true;
            return result;
        }
        finally
        {
            try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
        }
    }

    /// <summary>用打开密码解密 .glvpkg 加密证据包并解压到 导出\已解密_… 目录，返回解压目录</summary>
    public static string OpenEncryptedPackage(string pkgPath, string passphrase, out int filesExtracted)
    {
        filesExtracted = 0;
        var bytes = File.ReadAllBytes(pkgPath);
        if (bytes.Length < 4 + VaultCrypto.SaltSize + 16 || bytes[0] != 'G' || bytes[1] != 'L' || bytes[2] != 'P' || bytes[3] != '1')
            throw new InvalidDataException("不是有效的加密证据包（.glvpkg）文件");
        var salt = new byte[VaultCrypto.SaltSize];
        Buffer.BlockCopy(bytes, 4, salt, 0, salt.Length);
        var container = new byte[bytes.Length - 4 - salt.Length];
        Buffer.BlockCopy(bytes, 4 + salt.Length, container, 0, container.Length);
        var key = VaultCrypto.DeriveKey(passphrase, salt, VaultCrypto.DefaultIterations);
        var zipBytes = VaultCrypto.DecryptBytes(container, key); // 密码错误或文件损坏会抛 CryptographicException
        string tmpZip = Path.Combine(Path.GetTempPath(), "GuanlanVigil", "open_" + Guid.NewGuid().ToString("N") + ".zip");
        string outDir = Path.Combine(ExportDir, $"已解密_{AppPaths.SafeName(Path.GetFileNameWithoutExtension(pkgPath))}_{DateTime.Now:yyyyMMdd_HHmmss}");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(tmpZip)!);
            File.WriteAllBytes(tmpZip, zipBytes);
            Directory.CreateDirectory(outDir);
            ZipFile.ExtractToDirectory(tmpZip, outDir, true);
            filesExtracted = Directory.GetFiles(outDir, "*", SearchOption.AllDirectories).Length;
            return outDir;
        }
        finally
        {
            try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
        }
    }

    private static ExportResult WriteZip(IReadOnlyList<TriggerEvent> events, string zipPath)
    {
        var result = new ExportResult { EventCount = events.Count, ZipPath = zipPath };

        using var fs = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create, false, Encoding.UTF8);
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var csv = new StringBuilder();
        csv.AppendLine("序号,任务名,触发时间,触发原因,置信度/强度,检测方式,记录方式,时间条,触发时任务备注,截图文件,时间区域截图,短视频,打包文件列表");

        int idx = 0;
        foreach (var ev in events)
        {
            idx++;
            var packed = new List<string>();
            var missing = new List<string>();

            void AddFile(string rel)
            {
                if (string.IsNullOrWhiteSpace(rel)) return;
                string abs = AppPaths.ToAbs(rel);
                if (!File.Exists(abs)) { missing.Add(Path.GetFileName(abs) + "（缺失）"); result.MissingCount++; return; }
                string entryName = BuildEntryName(rel, abs);
                packed.Add(entryName);
                if (!added.Add(entryName)) return;
                try
                {
                    var bytes = SecureFiles.ReadAllBytes(abs);
                    using var es = zip.CreateEntry(entryName, CompressionLevel.Fastest).Open();
                    es.Write(bytes, 0, bytes.Length);
                    result.FileCount++;
                }
                catch
                {
                    missing.Add(Path.GetFileName(abs) + "（打包失败）");
                }
            }

            foreach (var f in ev.Files) AddFile(f);
            AddFile(ev.TimeImage);
            AddFile(ev.Video);

            string timeMode = ev.TimeOverlay ? "已合并到画面" : (!string.IsNullOrEmpty(ev.TimeImage) ? "单独保存" : "未使用");
            string filesCell = packed.Count > 0 ? string.Join(" | ", packed) + (missing.Count > 0 ? " | " + string.Join(" | ", missing) : "") : (missing.Count > 0 ? string.Join(" | ", missing) : (ev.CaptureMode.Contains("监测提醒") ? "无（提醒记录）" : "无（仅记录时间）"));
            csv.AppendLine(string.Join(",",
                idx.ToString(),
                Csv(ev.TaskName),
                Csv(ev.Time.ToString("yyyy-MM-dd HH:mm:ss.fff")),
                Csv(ev.Reason),
                ev.Score.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                Csv(ev.DetectionMode),
                Csv(ev.CaptureMode),
                Csv(timeMode),
                Csv(ev.Note),
                Csv(string.Join(" | ", ev.Files.Select(f => Path.GetFileName(AppPaths.ToAbs(f))))),
                Csv(string.IsNullOrEmpty(ev.TimeImage) ? "" : Path.GetFileName(AppPaths.ToAbs(ev.TimeImage))),
                Csv(string.IsNullOrEmpty(ev.Video) ? "" : Path.GetFileName(AppPaths.ToAbs(ev.Video))),
                Csv(filesCell)));
        }

        var csvEntry = zip.CreateEntry("事件清单.csv", CompressionLevel.Optimal);
        using (var sw = new StreamWriter(csvEntry.Open(), new UTF8Encoding(true)))
            sw.Write(csv.ToString());

        var readme = zip.CreateEntry("导出说明.txt", CompressionLevel.Optimal);
        using (var sw = new StreamWriter(readme.Open(), new UTF8Encoding(true)))
        {
            sw.Write("Guanlan Vigil证据包\r\n====================\r\n" +
                     "本压缩包由Guanlan Vigil导出，包含事件清单.csv以及对应的截图、时间条图片和短视频文件。\r\n" +
                     "CSV 文件使用 UTF-8（带 BOM）编码，可直接用 Excel 打开。\r\n" +
                     "文件按“截图\\任务名\\文件名”和“录像\\任务名\\文件名”存放。\r\n" +
                     "说明：设置了时间区域的任务，时间条已直接合并到截图/视频画面中；仅“仅记录触发时间”且未录像时才会出现单独的时间区域截图。\r\n" +
                     $"导出时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\n事件数：{events.Count}，打包文件数：{result.FileCount}\r\n");
        }

        return result;
    }

    private static string BuildEntryName(string rel, string abs)
    {
        string name = Path.GetFileName(abs);
        // 尽量保留“截图\任务名\文件”或“录像\任务名\文件”的结构
        string full = Path.GetFullPath(abs);
        string baseDir = Path.GetFullPath(AppPaths.BaseDir);
        if (full.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase))
        {
            string r = Path.GetRelativePath(baseDir, full);
            if (!r.StartsWith("..", StringComparison.Ordinal)) return r.Replace('\\', '/');
        }
        return "文件/" + name;
    }

    private static string Csv(string? s)
    {
        s ??= "";
        if (s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0) return s;
        return "\"" + s.Replace("\"", "\"\"") + "\"";
    }
}

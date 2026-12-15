using System.Globalization;
using System.IO.Compression;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PropertyManager.Core.Data;

namespace PropertyManager.Core.Services;

/// <summary>The files checked against a restored database, including files needed from the removed-files folder.</summary>
public record BackupTestResult(int Checked, List<string> Problems, List<string> Recoverable);

/// <summary>Opens a temporary, read-only database copy and checks its lease documents and original expense receipts.</summary>
internal static class BackupRestoreTest
{
    private sealed record Reference(string Kind, string Name, string Key, long Bytes);

    public static async Task<BackupTestResult> RunAsync(string folder, string zip, CancellationToken ct)
    {
        var temp = Directory.CreateTempSubdirectory("pm-restore-test-");
        var path = Path.Combine(temp.FullName, "propertymanager.db");
        try
        {
            using (var archive = ZipFile.OpenRead(zip))
            {
                var entry = archive.GetEntry("propertymanager.db") ?? throw new InvalidDataException("The backup does not contain the app's database.");
                using var source = entry.Open();
                await using var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await source.CopyToAsync(destination, ct);
            }

            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
            }.ToString());
            await connection.OpenAsync(ct);
            using var check = connection.CreateCommand();
            check.CommandText = "PRAGMA integrity_check";
            if (!Equals(await check.ExecuteScalarAsync(ct), "ok"))
                throw new InvalidDataException("The copied database failed SQLite's integrity check.");

            await using var db = new PropertyManagerDbContext(new DbContextOptionsBuilder<PropertyManagerDbContext>().UseSqlite(connection).Options);
            var refs = await db.LeaseDocuments.Select(d => new Reference("Lease document", d.FileName, d.StorageKey, d.SizeBytes)).ToListAsync(ct);
            refs.AddRange(await db.ExpenseReceipts.Select(d => new Reference("Receipt", d.FileName, d.StorageKey, d.SizeBytes)).ToListAsync(ct));
            var result = new BackupTestResult(refs.Count, [], []);
            var removed = Path.Combine(folder, "documents-removed");
            var bins = Directory.Exists(removed) ? Directory.GetDirectories(removed)
                .Where(p => DateOnly.TryParseExact(Path.GetFileName(p), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)).ToArray() : [];
            foreach (var file in refs)
            {
                ct.ThrowIfCancellationRequested();
                var label = $"{file.Kind}: {file.Name}";
                if (string.IsNullOrWhiteSpace(file.Key) || file.Key.StartsWith('.') || file.Key.IndexOfAny(['/', '\\', ':', '\0']) >= 0)
                {
                    result.Problems.Add($"{label} — invalid stored file name.");
                    continue;
                }
                bool Fits(string directory)
                {
                    var info = new FileInfo(Path.Combine(directory, file.Key));
                    return info.Exists && info.Length == file.Bytes;
                }
                if (Fits(Path.Combine(folder, "documents"))) continue;
                if (bins.FirstOrDefault(Fits) is { } bin)
                    result.Recoverable.Add($"{label} — {Path.GetRelativePath(folder, Path.Combine(bin, file.Key))}");
                else
                    result.Problems.Add($"{label} — missing or not the expected size ({file.Key}).");
            }
            return result;
        }
        finally
        {
            File.Delete(path + "-wal");
            File.Delete(path + "-shm");
            File.Delete(path);
            temp.Delete();
        }
    }
}

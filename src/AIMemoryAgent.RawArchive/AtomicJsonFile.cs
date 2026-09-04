using System.Text.Json;

namespace AIMemoryAgent.RawArchive;

internal static class AtomicJsonFile
{
    private const int RetryCount = 8;
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static T? Read<T>(string path)
    {
        if (!File.Exists(path))
        {
            return default;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return JsonSerializer.Deserialize<T>(stream, Options);
    }

    public static void WriteMutable<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        WriteTemporary(temporary, value);
        MoveWithRetry(temporary, path, overwrite: true);
    }

    public static bool WriteImmutable<T>(string path, T value)
    {
        if (File.Exists(path))
        {
            VerifyImmutable(path, value);
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        WriteTemporary(temporary, value);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temporary, path, overwrite: false);
                File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
                return true;
            }
            catch (IOException) when (File.Exists(path))
            {
                DeleteWithRetry(temporary);
                VerifyImmutable(path, value);
                return false;
            }
            catch (IOException) when (attempt < RetryCount)
            {
                Thread.Sleep(RetryDelay(attempt));
            }
        }
    }

    public static void MoveWithRetry(string source, string destination, bool overwrite)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(source, destination, overwrite);
                return;
            }
            catch (IOException) when (attempt < RetryCount)
            {
                Thread.Sleep(RetryDelay(attempt));
            }
        }
    }

    public static void DeleteWithRetry(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        File.SetAttributes(path, FileAttributes.Normal);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (IOException) when (attempt < RetryCount)
            {
                Thread.Sleep(RetryDelay(attempt));
            }
        }
    }

    private static void VerifyImmutable<T>(string path, T expected)
    {
        var existing = Read<T>(path);
        if (!EqualityComparer<T>.Default.Equals(existing, expected))
        {
            throw new InvalidDataException("Immutable Raw Archive metadata conflicts with an existing object.");
        }
    }

    private static void WriteTemporary<T>(string path, T value)
    {
        using var stream = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            64 * 1024,
            FileOptions.WriteThrough);
        JsonSerializer.Serialize(stream, value, Options);
        stream.Flush(flushToDisk: true);
    }

    private static TimeSpan RetryDelay(int attempt) =>
        TimeSpan.FromMilliseconds(Math.Min(500, 20 * (1 << Math.Min(attempt, 4))));
}

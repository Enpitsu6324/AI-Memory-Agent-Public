using System.Text;

namespace AIMemoryAgent.Canonical;

public static class CorpusChangeMarker
{
    public static string? Read(string controlRoot, string corpus)
    {
        var path = MarkerPath(controlRoot, corpus);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public static void Mark(string controlRoot, string corpus)
    {
        Directory.CreateDirectory(controlRoot);
        var path = MarkerPath(controlRoot, corpus);
        var token = Guid.NewGuid().ToString("N");
        var temporary = path + "." + token + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(Encoding.ASCII.GetBytes(token));
            stream.Flush(true);
        }
        File.Move(temporary, path, overwrite: true);
    }

    private static string MarkerPath(string controlRoot, string corpus) =>
        Path.Combine(controlRoot, corpus + "-change-v1");
}

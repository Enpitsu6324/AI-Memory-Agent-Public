namespace AIMemoryAgent.Testing;

public sealed class TestSuite(string name)
{
    private readonly List<(string Name, Action Body)> _tests = [];
    public void Add(string testName, Action body) => _tests.Add((testName, body));

    public int Run()
    {
        var failures = 0;
        foreach (var test in _tests)
        {
            try
            {
                test.Body();
                Console.WriteLine($"PASS {name}.{test.Name}");
            }
            catch (Exception exception)
            {
                failures++;
                Console.WriteLine($"FAIL {name}.{test.Name}: {exception}");
            }
        }

        Console.WriteLine($"RESULT {name}: {_tests.Count - failures}/{_tests.Count} passed");
        return failures == 0 ? 0 : 1;
    }
}

public static class Check
{
    public static void True(bool condition, string message = "Expected true.")
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static void False(bool condition, string message = "Expected false.") => True(!condition, message);

    public static void Equal<T>(T expected, T actual, string? message = null) where T : notnull
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException(message ?? $"Expected '{expected}', got '{actual}'.");
        }
    }

    public static void Contains(string expected, string actual)
    {
        if (!actual.Contains(expected, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Expected text to contain '{expected}'.");
        }
    }
}

public sealed class TemporaryDirectory : IDisposable
{
    public TemporaryDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "aimemory-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }
    public void Dispose()
    {
        if (Directory.Exists(Path))
        {
            foreach (var file in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories).ToArray())
            {
                try
                {
                    if (File.Exists(file))
                    {
                        File.SetAttributes(file, FileAttributes.Normal);
                    }
                }
                catch (FileNotFoundException)
                {
                    // A crash-recovery worker may atomically move a temp file after enumeration.
                }
                catch (DirectoryNotFoundException)
                {
                    // The test-owned temporary path has already been reconciled.
                }
            }

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    Directory.Delete(Path, recursive: true);
                    break;
                }
                catch (IOException) when (attempt < 9)
                {
                    Thread.Sleep(50 * (attempt + 1));
                }
            }
        }
    }
}

using System.Security.Cryptography;

namespace AIMemoryAgent.Canonical;

public sealed record CanonicalIntegrityResult(bool Passed, int FilesVerified, int Failures);

public sealed class CanonicalIntegrityVerifier
{
    public CanonicalIntegrityResult VerifyConversation(string conversationDirectory)
    {
        var manifestPath = Path.Combine(conversationDirectory, "integrity.manifest");
        if (!File.Exists(manifestPath))
        {
            return new CanonicalIntegrityResult(false, 0, 1);
        }

        var failures = 0;
        var verified = 0;
        foreach (var line in File.ReadLines(manifestPath))
        {
            if (!line.StartsWith("File: ", StringComparison.Ordinal))
            {
                continue;
            }

            var parts = line[6..].Split(" sha256:", 2, StringSplitOptions.None);
            if (parts.Length != 2)
            {
                failures++;
                continue;
            }

            var path = Path.Combine(conversationDirectory, parts[0].Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
            {
                failures++;
                continue;
            }

            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var actual = Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
            failures += string.Equals(actual, parts[1], StringComparison.Ordinal) ? 0 : 1;
            verified++;
        }

        return new CanonicalIntegrityResult(failures == 0 && verified > 0, verified, failures);
    }
}

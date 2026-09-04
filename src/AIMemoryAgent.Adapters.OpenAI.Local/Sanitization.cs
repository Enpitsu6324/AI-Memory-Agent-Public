using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AIMemoryAgent.Adapters.OpenAI.Local;

public static partial class Sanitization
{
    [GeneratedRegex("^[A-Za-z0-9_.:-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeSchemaTokenRegex();

    public static string SchemaToken(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && SafeSchemaTokenRegex().IsMatch(value))
        {
            return value;
        }

        return "other#" + StableTag(value ?? string.Empty, 12);
    }

    public static string StableTag(string value, int hexCharacters = 16)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash).ToLowerInvariant()[..hexCharacters];
    }

    public static string Fingerprint(IEnumerable<string> components)
    {
        var normalized = string.Join("\n", components.Order(StringComparer.Ordinal));
        return "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
    }
}

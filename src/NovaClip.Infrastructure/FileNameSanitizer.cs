using System.Text;
using NovaClip.Core;

namespace NovaClip.Infrastructure;

public sealed class FileNameSanitizer : IFileNameSanitizer
{
    private static readonly char[] InvalidCharacters = Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']).Distinct().ToArray();
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public string Sanitize(string value, string fallback = "video")
    {
        var candidate = Clean(value);
        if (candidate.Length == 0) candidate = Clean(fallback);
        return candidate.Length == 0 ? "video" : candidate;
    }

    private static string Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var builder = new StringBuilder(value.Length);
        foreach (var character in value.AsSpan().Trim())
            builder.Append(InvalidCharacters.Contains(character) || char.IsControl(character) ? '_' : character);

        var candidate = builder.ToString().Trim().TrimEnd('.', ' ');
        if (ReservedNames.Contains(candidate.Split('.', 2)[0].TrimEnd())) candidate = "_" + candidate;
        const int maxLength = 180;
        if (candidate.Length <= maxLength) return candidate;

        var extension = Path.GetExtension(candidate);
        if (extension.Length >= maxLength) extension = string.Empty;
        var prefixLength = maxLength - extension.Length;
        if (char.IsHighSurrogate(candidate[prefixLength - 1])) prefixLength--;
        var prefix = candidate[..prefixLength].TrimEnd('.', ' ');
        return prefix + extension;
    }

    public string GetAvailablePath(string directory, string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (!Path.IsPathFullyQualified(directory) || fileName is "." or ".." || fileName.IndexOfAny(['/', '\\', '\0']) >= 0 || Path.GetFileName(fileName) != fileName) throw new ArgumentException("A rooted directory and a single file name are required.");
        Directory.CreateDirectory(directory);
        // This method is retained for compatibility only. It deliberately does not
        // claim a path is free; callers must use IOutputReservationService.
        return Path.Combine(directory, fileName);
    }
}

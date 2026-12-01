namespace Nagi.Core.Helpers;

/// <summary>
/// Builds SQL LIKE patterns that treat user-entered wildcard characters literally.
/// </summary>
public static class LikePatternHelper
{
    public const string EscapeCharacter = "!";

    public static string CreateContainsPattern(string value)
    {
        var escaped = value
            .Replace(EscapeCharacter, EscapeCharacter + EscapeCharacter, StringComparison.Ordinal)
            .Replace("%", EscapeCharacter + "%", StringComparison.Ordinal)
            .Replace("_", EscapeCharacter + "_", StringComparison.Ordinal);
        return $"%{escaped}%";
    }

    /// <summary>
    /// Matches an escaped SQL LIKE pattern without regard to Unicode letter case. For database queries only.
    /// </summary>
    public static bool Matches(string? text, string pattern, string escapeCharacter) =>
        throw new NotSupportedException("This method must be translated to a database query.");
}

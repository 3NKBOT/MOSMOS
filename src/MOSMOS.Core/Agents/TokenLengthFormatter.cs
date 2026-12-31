using System.Globalization;

namespace MOSMOS.Core.Agents;

/// <summary>
/// Formats token counts for the compact length label shown beside the circular context ring, for example 85000
/// becomes "85k" and 1250000 becomes "1.3m". Pure and culture-invariant so it can be unit tested without WPF.
/// </summary>
public static class TokenLengthFormatter
{
    public static string FormatCompact(long tokens)
    {
        if (tokens <= 0)
        {
            return "0";
        }

        if (tokens >= 1_000_000)
        {
            return (tokens / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "m";
        }

        return tokens >= 1_000
            ? (tokens / 1_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "k"
            : tokens.ToString(CultureInfo.InvariantCulture);
    }
}

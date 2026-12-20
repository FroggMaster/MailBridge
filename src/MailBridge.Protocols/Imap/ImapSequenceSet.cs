using System.Globalization;
using System.Text;

namespace MailBridge.Protocols.Imap;

/// <summary>Parses and formats the IMAP sequence sets used by FETCH, STORE, SEARCH, COPY, MOVE and EXPUNGE.</summary>
internal sealed class ImapSequenceSet
{
    private readonly List<(uint Start, uint End, bool StartStar, bool EndStar)> _segments;

    private ImapSequenceSet(List<(uint Start, uint End, bool StartStar, bool EndStar)> segments)
    {
        _segments = segments;
    }

    /// <summary>Parses a sequence set such as <c>1:5,7,9:*</c>.</summary>
    /// <param name="text">The sequence set text.</param>
    /// <returns>The parsed set.</returns>
    public static ImapSequenceSet Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ImapSyntaxException("The sequence set is empty.");
        }

        List<(uint Start, uint End, bool StartStar, bool EndStar)> segments = [];
        foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            string range = part.Trim();
            int colon = range.IndexOf(':', StringComparison.Ordinal);
            if (colon < 0)
            {
                (uint value, bool star) = ParseNumber(range);
                segments.Add((value, value, star, star));
            }
            else
            {
                (uint start, bool startStar) = ParseNumber(range[..colon].Trim());
                (uint end, bool endStar) = ParseNumber(range[(colon + 1)..].Trim());
                segments.Add((start, end, startStar, endStar));
            }
        }

        if (segments.Count == 0)
        {
            throw new ImapSyntaxException("The sequence set has no values.");
        }

        return new ImapSequenceSet(segments);
    }

    /// <summary>Determines whether a sequence number or UID is covered by the set.</summary>
    /// <param name="value">The sequence number or UID to test.</param>
    /// <param name="maximumValue">The largest sequence number or UID in use, substituted for <c>*</c>.</param>
    /// <returns>Whether the value is in the set.</returns>
    public bool Contains(uint value, uint maximumValue)
    {
        uint starValue = maximumValue == 0 ? 1 : maximumValue;
        foreach ((uint start, uint end, bool startStar, bool endStar) in _segments)
        {
            uint resolvedStart = startStar ? starValue : start;
            uint resolvedEnd = endStar ? starValue : end;
            uint low = Math.Min(resolvedStart, resolvedEnd);
            uint high = Math.Max(resolvedStart, resolvedEnd);
            if (value >= low && value <= high)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Formats a collection of numbers as a compact sequence set.</summary>
    /// <param name="values">The UIDs or sequence numbers.</param>
    /// <returns>The formatted set.</returns>
    public static string Format(IEnumerable<uint> values)
    {
        List<uint> sorted = [.. values.Distinct().OrderBy(static value => value)];
        if (sorted.Count == 0)
        {
            return string.Empty;
        }

        StringBuilder builder = new();
        int index = 0;
        while (index < sorted.Count)
        {
            int startIndex = index;
            while (index + 1 < sorted.Count && sorted[index + 1] == sorted[index] + 1)
            {
                index++;
            }

            if (startIndex > 0)
            {
                builder.Append(',');
            }

            builder.Append(sorted[startIndex].ToString(CultureInfo.InvariantCulture));
            if (index > startIndex)
            {
                builder.Append(':').Append(sorted[index].ToString(CultureInfo.InvariantCulture));
            }

            index++;
        }

        return builder.ToString();
    }

    private static (uint Value, bool Star) ParseNumber(string text)
    {
        if (text == "*")
        {
            return (0, true);
        }

        if (!uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out uint value) || value == 0)
        {
            throw new ImapSyntaxException("Invalid sequence number '" + text + "'.");
        }

        return (value, false);
    }
}

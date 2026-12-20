using System.Text;

namespace MailBridge.Protocols.Imap;

/// <summary>Encodes and decodes mailbox names in the modified UTF-7 form required by IMAP4rev1.</summary>
internal static class ModifiedUtf7
{
    /// <summary>Decodes a modified UTF-7 mailbox name.</summary>
    /// <param name="encoded">The encoded name.</param>
    /// <returns>The decoded name.</returns>
    public static string Decode(string encoded)
    {
        ArgumentNullException.ThrowIfNull(encoded);
        StringBuilder builder = new(encoded.Length);
        int index = 0;
        while (index < encoded.Length)
        {
            char character = encoded[index];
            if (character != '&')
            {
                builder.Append(character);
                index++;
                continue;
            }

            int end = encoded.IndexOf('-', index + 1);
            if (end < 0)
            {
                throw new FormatException("The modified UTF-7 mailbox name has an unterminated shift sequence.");
            }

            if (end == index + 1)
            {
                builder.Append('&');
                index = end + 1;
                continue;
            }

            string base64 = encoded[(index + 1)..end].Replace(',', '/');
            int remainder = base64.Length % 4;
            if (remainder == 1)
            {
                throw new FormatException("The modified UTF-7 mailbox name has an invalid base64 sequence.");
            }

            if (remainder > 0)
            {
                base64 += new string('=', 4 - remainder);
            }

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(base64);
            }
            catch (FormatException ex)
            {
                throw new FormatException("The modified UTF-7 mailbox name has an invalid base64 sequence.", ex);
            }

            if ((bytes.Length & 1) != 0)
            {
                throw new FormatException("The modified UTF-7 mailbox name has an odd number of bytes.");
            }

            for (int offset = 0; offset < bytes.Length; offset += 2)
            {
                builder.Append((char)((bytes[offset] << 8) | bytes[offset + 1]));
            }

            index = end + 1;
        }

        return builder.ToString();
    }

    /// <summary>Encodes a mailbox name in modified UTF-7.</summary>
    /// <param name="value">The decoded name.</param>
    /// <returns>The encoded name.</returns>
    public static string Encode(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        StringBuilder builder = new(value.Length);
        int index = 0;
        while (index < value.Length)
        {
            char character = value[index];
            if (character == '&')
            {
                builder.Append("&-");
                index++;
                continue;
            }

            if (character is >= (char)0x20 and <= (char)0x7E)
            {
                builder.Append(character);
                index++;
                continue;
            }

            int start = index;
            while (index < value.Length && (value[index] < 0x20 || value[index] > 0x7E))
            {
                if (value[index] == '&')
                {
                    break;
                }

                index++;
            }

            int count = index - start;
            byte[] bytes = new byte[count * 2];
            for (int offset = 0; offset < count; offset++)
            {
                char unit = value[start + offset];
                bytes[offset * 2] = (byte)(unit >> 8);
                bytes[(offset * 2) + 1] = (byte)(unit & 0xFF);
            }

            string base64 = Convert.ToBase64String(bytes).TrimEnd('=').Replace('/', ',');
            builder.Append('&').Append(base64).Append('-');
        }

        return builder.ToString();
    }
}

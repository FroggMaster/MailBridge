namespace MailBridge.Protocols.Imap;

/// <summary>The IMAP capability string advertised by the server.</summary>
internal static class ImapCapabilities
{
    /// <summary>The implemented capabilities other than <c>STARTTLS</c>, in the order the server advertises them.</summary>
    public static readonly IReadOnlyList<string> Supported =
    [
        "IMAP4rev1",
        "ID",
        "UIDPLUS",
        "LITERAL+",
        "IDLE",
        "NAMESPACE",
        "SPECIAL-USE",
        "SASL-IR",
        "MOVE",
        "UNSELECT",
        "AUTH=PLAIN",
        "AUTH=LOGIN",
    ];

    /// <summary>Builds the capability string, including <c>STARTTLS</c> only when it may be offered.</summary>
    /// <param name="includeStartTls">Whether the connection is a plaintext connection that can upgrade to TLS.</param>
    /// <returns>The capability string.</returns>
    public static string Build(bool includeStartTls)
    {
        if (!includeStartTls)
        {
            return string.Join(' ', Supported);
        }

        return "STARTTLS " + string.Join(' ', Supported);
    }
}

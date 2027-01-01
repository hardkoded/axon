using System.Text;
using System.Text.Json;

namespace Makomatic.Internal;

/// <summary>Every code a failure carries.</summary>
internal static class Codes
{
    public const string StaleRef = "STALE_REF";
    public const string ElementNotFound = "ELEMENT_NOT_FOUND";
    public const string ActionNotSupported = "ACTION_NOT_SUPPORTED";
    public const string ActionFailed = "ACTION_FAILED";
    public const string AppNotFound = "APP_NOT_FOUND";
    public const string WindowNotFound = "WINDOW_NOT_FOUND";
    public const string AppUnresponsive = "APP_UNRESPONSIVE";
    public const string PermDenied = "PERM_DENIED";
    public const string PolicyDenied = "POLICY_DENIED";
    public const string Timeout = "TIMEOUT";
    public const string InvalidArgs = "INVALID_ARGS";
    public const string Internal = "INTERNAL";
}

/// <summary>
/// A failure, with a code from the closed list the JavaScript side maps, and whether a failed input may have reached
/// the app's content (<see cref="Delivered"/>).
/// </summary>
internal sealed class Failure(string code, string message, bool delivered) : Exception(message)
{
    public const string Retryable = "{\"retryable\":true}";

    public string Code { get; } = code;
    public bool Delivered { get; private set; } = delivered;

    /// <summary>The failure's details, as raw JSON.</summary>
    public string? Details { get; private set; }

    /// <summary>A failure that sent nothing.</summary>
    public static Failure Refused(string code, string message) => new(code, message, false);

    /// <summary>A failure after input may have reached the app.</summary>
    public static Failure Unconfirmed(string code, string message) => new(code, message, true);

    /// <summary>How many available option labels a missing-option error lists before summarizing the rest.</summary>
    public const int MaxListedOptions = 20;

    /// <summary>Maximum Unicode scalar values shown for a single listed option label before truncating with <c>…</c>.</summary>
    public const int MaxListedOptionChars = 80;

    /// <summary>
    /// Formats a missing-option failure message, appending a deduplicated, bounded list of non-empty available option
    /// labels when any exist.
    /// </summary>
    public static string MissingOptionMessage(string subject, string wanted, IReadOnlyList<string> available)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unique = new List<string>();
        foreach (var label in available)
        {
            if (!string.IsNullOrWhiteSpace(label) && seen.Add(label)) unique.Add(label);
        }

        var message = $"{subject} has no option \"{wanted}\"";
        if (unique.Count == 0) return message;
        var shown = string.Join(", ", unique.Take(MaxListedOptions).Select(label => $"\"{Truncated(label)}\""));
        var extra = unique.Count - MaxListedOptions;
        return extra > 0 ? $"{message} (available: {shown}, and {extra} more)" : $"{message} (available: {shown})";
    }

    private static string Truncated(string label)
    {
        var (length, runes) = (0, 0);
        foreach (var rune in label.EnumerateRunes())
        {
            if (runes++ == MaxListedOptionChars) return string.Concat(label.AsSpan(0, length), "…");
            length += rune.Utf16SequenceLength;
        }

        return label;
    }

    public static Failure TimedOut(string what) => Refused(Codes.Timeout, $"{what} ran out of time");

    /// <summary>The same failure (code, delivery, details) saying something else.</summary>
    public Failure WithMessage(string message) => new(Code, message, Delivered) { Details = Details };

    public Failure WithDetails(string json) { Details = json; return this; }

    /// <summary>The same failure, marked as one that may have reached the app.</summary>
    public Failure AsDelivered() { Delivered = true; return this; }

    public void WriteEnvelope(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteBoolean("ok"u8, false);
        writer.WriteStartObject("error"u8);
        writer.WriteString("code"u8, Code);
        writer.WriteString("message"u8, Message);
        writer.WriteStartObject("disposition"u8);
        writer.WriteString("delivery"u8, Delivered ? "delivered_unverified"u8 : "not_delivered"u8);
        writer.WriteEndObject();
        if (Details is not null)
        {
            writer.WritePropertyName("details"u8);
            writer.WriteRawValue(Details);
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }
}

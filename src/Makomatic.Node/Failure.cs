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

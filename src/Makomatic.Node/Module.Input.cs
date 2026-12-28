using System.Text.Json;

namespace Makomatic.Internal;

/// <summary>The exports about keyboard input that send nothing.</summary>
internal static unsafe partial class Module
{
    internal static void RegisterInput(nint env, nint exports, nint state)
    {
        Napi.Async(env, exports, state, "checkCombo", CheckCombo);
    }

    /// <summary>
    /// Checks that a key combo can be pressed on this computer's keyboard layout, the way <c>press</c> reads it, and
    /// sends nothing: a caller that moves focus first can refuse a combo the layout cannot type before anything changed.
    /// </summary>
    private static void CheckCombo(in Call call, Utf8JsonWriter data)
    {
        Input.CheckCombo(Arguments(call.Arg(0), Text));
        data.WriteStartObject();
        data.WriteEndObject();
    }
}

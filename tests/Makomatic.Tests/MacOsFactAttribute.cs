namespace Makomatic.Tests;

/// <summary>A test that calls the macOS frameworks.</summary>
public sealed class MacOsFactAttribute : FactAttribute
{
    public MacOsFactAttribute()
    {
        if (!OperatingSystem.IsMacOS()) Skip = "needs macOS and its accessibility API";
    }
}

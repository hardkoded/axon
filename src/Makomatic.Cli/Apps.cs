using System.Runtime.InteropServices;

namespace Makomatic.Cli;

/// <summary>One running app that owns at least one normal window.</summary>
internal readonly record struct App(int Pid, string Name);

/// <summary>The apps that own windows, from the window server's list: reading it needs no permission and no answer from any app.</summary>
internal static unsafe partial class Apps
{
    private const string Graphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    [LibraryImport(Graphics)] private static partial nint CGWindowListCopyWindowInfo(uint option, uint relativeTo);

    private static readonly nint Library = NativeLibrary.Load(Graphics);
    private static readonly nint OwnerKey = CF.Constant(Library, "kCGWindowOwnerPID");
    private static readonly nint OwnerNameKey = CF.Constant(Library, "kCGWindowOwnerName");
    private static readonly nint LayerKey = CF.Constant(Library, "kCGWindowLayer");

    /// <summary>Every app with a window at the normal level, the frontmost first.</summary>
    public static List<App> List()
    {
        const uint All = 0, ExcludeDesktop = 1 << 4;
        var apps = new List<App>();
        var list = CGWindowListCopyWindowInfo(All | ExcludeDesktop, 0);
        if (list == 0) return apps;
        var count = CF.CFArrayGetCount(list);
        for (nint index = 0; index < count; index++)
        {
            var entry = CF.CFArrayGetValueAtIndex(list, index);
            if (Integer(entry, LayerKey) != 0 || Integer(entry, OwnerKey) is not { } pid) continue;
            if (apps.Exists(app => app.Pid == pid)) continue;
            var name = CF.CFDictionaryGetValue(entry, OwnerNameKey);
            apps.Add(new App((int)pid, name == 0 ? "" : CF.ToString(name)));
        }

        CF.CFRelease(list);
        return apps;
    }

    /// <summary>
    /// The process an argument names: a process id, or an app's name, whole or in part, in any letter case.
    /// </summary>
    public static int Resolve(string app)
    {
        if (int.TryParse(app, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var pid)) return pid;
        var apps = List();
        var matches = apps.FindAll(candidate => candidate.Name.Equals(app, StringComparison.OrdinalIgnoreCase));
        if (matches.Count == 0) matches = apps.FindAll(candidate => candidate.Name.Contains(app, StringComparison.OrdinalIgnoreCase));
        return matches.Count switch
        {
            1 => matches[0].Pid,
            0 => throw Failure.Refused(Codes.AppNotFound, $"no running app with a window is named \"{app}\"; run `makomatic apps` to list them"),
            _ => throw Failure.Refused(Codes.InvalidArgs, $"\"{app}\" names more than one app ({string.Join(", ", matches.ConvertAll(match => $"{match.Name} {match.Pid}"))}); pass the process id"),
        };
    }

    private static long? Integer(nint dictionary, nint key)
    {
        var value = CF.CFDictionaryGetValue(dictionary, key);
        return value != 0 && CF.TryInt64(value, out var number) ? number : null;
    }
}

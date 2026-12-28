using System.Globalization;
using System.Runtime.InteropServices;

namespace Makomatic.Internal;

/// <summary>The machine around the app: permissions, whether the screen is locked, and window captures.</summary>
internal static unsafe partial class Machine
{
    private const string Graphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    [LibraryImport(Graphics)] private static partial byte CGPreflightScreenCaptureAccess();
    [LibraryImport(Graphics)] private static partial nint CGSessionCopyCurrentDictionary();
    [LibraryImport(Graphics)] private static partial int CGGetDisplaysWithRect(CGRect rect, uint max, uint* displays, uint* count);
    [LibraryImport(Graphics)] private static partial nint CGDisplayCopyDisplayMode(uint display);
    [LibraryImport(Graphics)] private static partial nuint CGDisplayModeGetPixelWidth(nint mode);
    [LibraryImport(Graphics)] private static partial nuint CGDisplayModeGetWidth(nint mode);
    [LibraryImport(Graphics)] private static partial void CGDisplayModeRelease(nint mode);

    /// <summary>Whether this process may capture the screen; asks no question of the user.</summary>
    internal static bool ScreenRecording => CGPreflightScreenCaptureAccess() != 0;

    /// <summary>Whether the console session's screen is locked; <c>null</c> when that cannot be told.</summary>
    internal static bool? ScreenLocked()
    {
        var session = CGSessionCopyCurrentDictionary();
        if (session == 0) return null;
        try
        {
            // The key is there only while the screen is locked.
            var value = CF.CFDictionaryGetValue(session, Names.Of("CGSSessionScreenIsLocked"));
            return value != 0 && value == CF.True;
        }
        finally
        {
            CF.CFRelease(session);
        }
    }

    /// <summary>The backing scale of the display a window is on: image pixels per point.</summary>
    private static double ScaleOf(Rect bounds)
    {
        var rect = new CGRect
        {
            Origin = new CGPoint { X = bounds.X, Y = bounds.Y },
            Size = new CGSize { Width = Math.Max(bounds.Width, 1.0), Height = Math.Max(bounds.Height, 1.0) },
        };
        uint display = 0, count = 0;
        if (CGGetDisplaysWithRect(rect, 1, &display, &count) != 0 || count == 0) return 1.0;
        var mode = CGDisplayCopyDisplayMode(display);
        if (mode == 0) return 1.0;
        var (pixels, points) = (CGDisplayModeGetPixelWidth(mode), CGDisplayModeGetWidth(mode));
        CGDisplayModeRelease(mode);
        return points == 0 ? 1.0 : (double)pixels / points;
    }

    /// <summary>Captures one window, without its shadow, into a PNG at <paramref name="path"/>; answers the display's scale.</summary>
    internal static double Screenshot(uint window, string path, Deadline deadline)
    {
        var bounds = Windows.ServerBounds(window) ?? throw Failure.Refused(Codes.WindowNotFound, $"window {window} is not on screen");
        Child child;
        try
        {
            // With this process's environment, as it is.
            child = Child.Spawn("/usr/sbin/screencapture", ["-x", "-o", "-t", "png", "-l", window.ToString(CultureInfo.InvariantCulture), path], null);
        }
        catch (IOException error)
        {
            throw Failure.Refused(Codes.Internal, $"could not run screencapture: {error.Message}");
        }

        using (child)
        {
            while (true)
            {
                bool exited, succeeded;
                try
                {
                    exited = child.TryWait(out succeeded);
                }
                catch (IOException error)
                {
                    throw Failure.Refused(Codes.Internal, $"screencapture failed: {error.Message}");
                }

                if (exited && succeeded) break;
                if (exited) throw CaptureFailed(window, child.ErrorText());
                if (deadline.Expired)
                {
                    child.KillAndWait();
                    throw Failure.TimedOut("the window capture");
                }

                Thread.Sleep(10);
            }
        }

        if (!Path.Exists(path)) throw CaptureFailed(window, "it wrote no image");
        return ScaleOf(bounds);
    }

    /// <summary>Why a capture failed: no Screen Recording permission, a window that closed meanwhile, or what <c>screencapture</c> said.</summary>
    private static Failure CaptureFailed(uint window, string said)
    {
        if (!ScreenRecording) return Failure.Refused(Codes.PermDenied, "screencapture could not capture the window; it needs Screen Recording permission");
        if (Windows.ServerBounds(window) is null) return Failure.Refused(Codes.WindowNotFound, $"window {window} closed before it could be captured");
        var detail = said.Length == 0 ? "it gave no reason" : said;
        return Failure.Refused(Codes.Internal, $"screencapture could not capture window {window}: {detail}");
    }
}

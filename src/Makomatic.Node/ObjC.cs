using System.Runtime.InteropServices;

namespace Makomatic.Internal;

/// <summary>The Objective-C runtime, as far as the driver uses it.</summary>
internal static partial class ObjC
{
    private const string Lib = "/usr/lib/libobjc.A.dylib";

    [LibraryImport(Lib)] internal static partial nint objc_autoreleasePoolPush();
    [LibraryImport(Lib)] internal static partial void objc_autoreleasePoolPop(nint pool);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint objc_getClass(string name);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint sel_registerName(string name);

    // objc_msgSend has no signature of its own: each import below is the one of the methods it is used for.
    [LibraryImport(Lib, EntryPoint = "objc_msgSend")] internal static partial nint Send(nint receiver, nint selector);
    [LibraryImport(Lib, EntryPoint = "objc_msgSend")] internal static partial nint Send(nint receiver, nint selector, nint argument);
    [LibraryImport(Lib, EntryPoint = "objc_msgSend")] internal static partial nint Send(nint receiver, nint selector, int argument);
    [LibraryImport(Lib, EntryPoint = "objc_msgSend")] internal static partial byte SendBool(nint receiver, nint selector);
    [LibraryImport(Lib, EntryPoint = "objc_msgSend")] internal static partial int SendInt(nint receiver, nint selector);
}

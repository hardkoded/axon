using System.Runtime.InteropServices;

namespace Makomatic.Internal;

/// <summary>What <see cref="Clipboard.Release"/> did.</summary>
internal enum Released
{
    /// <summary>Nothing was saved, or another session still holds the pasteboard.</summary>
    Kept,

    /// <summary>The saved items are back on the pasteboard.</summary>
    Restored,

    /// <summary>No session's key wrote the pasteboard, so it still holds the user's items.</summary>
    Unchanged,

    /// <summary>Something other than a session's key wrote the pasteboard last, and its items stay.</summary>
    Replaced,
}

/// <summary>
/// Keeps the user's clipboard across a session's Copy and Cut. Before a Copy or Cut shortcut goes to the app, every
/// item on the general pasteboard is saved with each of its types; when the last session that pressed one ends, the
/// saved items go back, unless something other than a session's key wrote the pasteboard since (the user copied
/// something new, which stays). The pasteboard's change count tells the writes apart.
///
/// One keeper serves the process, so the sessions of one <c>e2e mcp</c> server or one worker share it: a session that
/// ends while another still holds the pasteboard leaves the other's copy in place, and the last one restores.
///
/// The saved items are the user's data and can hold a password: nothing here logs, reports, or returns them.
/// </summary>
internal static unsafe partial class Clipboard
{
    /// <summary>How long a press waits for the app to write the pasteboard after its Copy or Cut, in milliseconds.</summary>
    private const double WriteWait = 1000;

    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(10);

    private const string ObjCLib = "/usr/lib/libobjc.A.dylib";

    [LibraryImport(ObjCLib, EntryPoint = "objc_msgSend")] private static partial byte SendBool(nint receiver, nint selector, nint argument);
    [LibraryImport(ObjCLib, EntryPoint = "objc_msgSend")] private static partial byte SendBool(nint receiver, nint selector, nint first, nint second);
    [LibraryImport(CF.Lib)] private static partial nint CFDataCreate(nint allocator, byte* bytes, nint length);
    [LibraryImport(CF.Lib)] private static partial nint CFDataGetLength(nint data);
    [LibraryImport(CF.Lib)] private static partial byte* CFDataGetBytePtr(nint data);

    // AppKit holds the pasteboard classes: it is loaded before they are looked up.
    private static readonly nint AppKit = NativeLibrary.Load("/System/Library/Frameworks/AppKit.framework/AppKit");
    private static readonly nint Pasteboard = ObjC.objc_getClass("NSPasteboard");
    private static readonly nint PasteboardItem = ObjC.objc_getClass("NSPasteboardItem");
    private static readonly nint GeneralPasteboard = ObjC.sel_registerName("generalPasteboard");
    private static readonly nint ChangeCountSelector = ObjC.sel_registerName("changeCount");
    private static readonly nint PasteboardItems = ObjC.sel_registerName("pasteboardItems");
    private static readonly nint Types = ObjC.sel_registerName("types");
    private static readonly nint DataForType = ObjC.sel_registerName("dataForType:");
    private static readonly nint ClearContents = ObjC.sel_registerName("clearContents");
    private static readonly nint New = ObjC.sel_registerName("new");
    private static readonly nint ReleaseSelector = ObjC.sel_registerName("release");
    private static readonly nint SetDataForType = ObjC.sel_registerName("setData:forType:");
    private static readonly nint WriteObjects = ObjC.sel_registerName("writeObjects:");

    /// <summary>The user's pasteboard while sessions hold it.</summary>
    private sealed class Kept
    {
        /// <summary>What the pasteboard held: each item's types and their data, in order.</summary>
        public required List<List<(string Type, byte[] Data)>> Contents;

        /// <summary>The change count when the contents were saved, then after each write a session's key made.</summary>
        public nint Count;

        /// <summary>Whether a session's key wrote the pasteboard since it was saved.</summary>
        public bool Written;

        public required SortedSet<uint> Holders;
    }

    /// <summary>What <see cref="Before"/> did for a holder: the change count to watch for the app's write, and whether the holder was not holding the pasteboard before.</summary>
    private readonly record struct Hold(nint Count, bool Added);

    private static readonly Lock Keeper = new();
    private static Kept? kept;

    /// <summary>
    /// One Copy or Cut at a time in the process, from the save to the end of the watch. Two that overlap would see
    /// each other's writes: a save could take the other session's copy for the user's, and a watch could miss its own
    /// app's write.
    /// </summary>
    private static readonly SemaphoreSlim Keys = new(1, 1);

    /// <summary>The general pasteboard.</summary>
    private static nint General() => ObjC.Send(Pasteboard, GeneralPasteboard);

    /// <summary>A number that changes with every write.</summary>
    private static nint ChangeCount(nint board) => ObjC.Send(board, ChangeCountSelector);

    private static List<List<(string Type, byte[] Data)>> Save(nint board)
    {
        var contents = new List<List<(string Type, byte[] Data)>>();
        var items = ObjC.Send(board, PasteboardItems);
        if (items == 0) return contents;
        var count = CF.CFArrayGetCount(items);
        for (nint index = 0; index < count; index++)
        {
            var item = CF.CFArrayGetValueAtIndex(items, index);
            var types = ObjC.Send(item, Types);
            var saved = new List<(string Type, byte[] Data)>();
            var kinds = types == 0 ? 0 : CF.CFArrayGetCount(types);
            for (nint at = 0; at < kinds; at++)
            {
                var kind = CF.CFArrayGetValueAtIndex(types, at);
                // A type whose owner provides no data (it quit, or refused) is left out; the rest of the item stays.
                var data = ObjC.Send(item, DataForType, kind);
                if (data == 0) continue;
                var length = (int)CFDataGetLength(data);
                var bytes = new byte[length];
                if (length > 0) new ReadOnlySpan<byte>(CFDataGetBytePtr(data), length).CopyTo(bytes);
                saved.Add((CF.ToString(kind), bytes));
            }

            contents.Add(saved);
        }

        return contents;
    }

    /// <summary>Replaces what the pasteboard holds with <paramref name="contents"/>; false when it took none of it.</summary>
    private static bool Restore(nint board, List<List<(string Type, byte[] Data)>> contents)
    {
        ObjC.Send(board, ClearContents);
        var items = new List<nint>();
        try
        {
            foreach (var types in contents)
            {
                if (types.Count == 0) continue;
                var item = ObjC.Send(PasteboardItem, New);
                items.Add(item);
                foreach (var (kind, bytes) in types)
                {
                    nint data;
                    fixed (byte* pointer = bytes) data = CFDataCreate(0, pointer, bytes.Length);
                    var name = CF.NewString(kind);
                    SendBool(item, SetDataForType, data, name);
                    CF.CFRelease(name);
                    CF.CFRelease(data);
                }
            }

            // An empty pasteboard is restored by the clear alone.
            if (items.Count == 0) return true;
            var array = CF.NewArray(CollectionsMarshal.AsSpan(items));
            var written = SendBool(board, WriteObjects, array) != 0;
            CF.CFRelease(array);
            return written;
        }
        finally
        {
            foreach (var item in items) ObjC.Send(item, ReleaseSelector);
        }
    }

    /// <summary>
    /// Before a Copy or Cut from <paramref name="holder"/>: saves the pasteboard unless it still holds what a
    /// session's key wrote there, or the items saved before.
    /// </summary>
    private static Hold Before(nint board, uint holder)
    {
        lock (Keeper)
        {
            var now = ChangeCount(board);
            if (kept is { } held && held.Count == now) return new Hold(now, held.Holders.Add(holder));
            // The pasteboard changed since the last save or write a session made: the user copied something, and that
            // is what goes back. Sessions that held the old items hold the new ones.
            var holders = kept?.Holders ?? [];
            var added = holders.Add(holder);
            kept = new Kept { Contents = Save(board), Count = now, Written = false, Holders = holders };
            return new Hold(now, added);
        }
    }

    /// <summary>
    /// Takes back the hold <see cref="Before"/> added for a key that was then not sent: the session's release may
    /// have run already. Items no one holds and no key wrote over are dropped, so the user's data does not stay in
    /// memory for nothing.
    /// </summary>
    private static void Unhold(uint holder)
    {
        lock (Keeper)
        {
            if (kept is null) return;
            kept.Holders.Remove(holder);
            if (kept.Holders.Count == 0 && !kept.Written) kept = null;
        }
    }

    /// <summary>The app wrote the pasteboard after the key: <paramref name="after"/> is its change count then.</summary>
    private static void Wrote(nint before, nint after)
    {
        lock (Keeper)
        {
            if (kept is null || kept.Count != before) return;
            kept.Count = after;
            kept.Written = true;
        }
    }

    /// <summary>
    /// Ends <paramref name="holder"/>'s hold. The last holder restores the saved items, if a session's key wrote the
    /// pasteboard last. Items a failed restore left with no holder are tried again by any session's release.
    /// </summary>
    private static Released ReleaseHold(nint board, uint holder)
    {
        lock (Keeper)
        {
            if (kept is not { } held) return Released.Kept;
            if (held.Holders.Count != 0 && (!held.Holders.Remove(holder) || held.Holders.Count != 0)) return Released.Kept;
            kept = null;
            if (!held.Written) return Released.Unchanged;
            if (ChangeCount(board) != held.Count) return Released.Replaced;
            if (Restore(board, held.Contents)) return Released.Restored;
            // Kept with no holder, so the next release tries again, this session's at dispose or a later session's:
            // the failed restore's own clear is not a write to keep. An ended session left as a holder would block
            // them all.
            held.Count = ChangeCount(board);
            kept = held;
            throw Failure.Refused(Codes.ActionFailed, "the clipboard held before the session's Copy or Cut could not be put back");
        }
    }

    /// <summary>
    /// Runs <paramref name="press"/> for a Copy or Cut from <paramref name="holder"/>, after any other in the process
    /// ends. <paramref name="press"/> calls the hook it is given after its menu scan, which saves the pasteboard, and
    /// again just before the key, which refuses the key when the pasteboard changed in between: a copy the user made
    /// during the press's last checks would be taken for the app's. Once a key that may have landed went out, the
    /// app's write is watched; a key refused after the save takes back the hold it added. A press that never calls
    /// the hook, as a background edit done through accessibility, saves and watches nothing.
    /// </summary>
    internal static T AroundPress<T>(uint holder, Deadline deadline, Func<Action, T> press)
    {
        Turn(deadline);
        try
        {
            Hold? hold = null;
            Failure? failed = null;
            T? pressed = default;
            try
            {
                pressed = press(() =>
                {
                    if (hold is { } saved)
                    {
                        // A read only: nothing slow may come between the press's last check on the app and its key.
                        if (ChangeCount(General()) != saved.Count)
                        {
                            throw Failure.Refused(Codes.ActionFailed, "press: the clipboard changed while the key was checked, so nothing was sent");
                        }
                    }
                    else
                    {
                        hold = Before(General(), holder);
                    }
                });
            }
            catch (Failure failure)
            {
                failed = failure;
            }
            catch (Exception error)
            {
                // Not a refusal the press chose: the key may have gone out, so the app's write is still watched and
                // what was saved is not dropped.
                failed = Failure.Unconfirmed(Codes.Internal, $"press: the native call failed: {error.GetType().Name}: {error.Message}");
            }

            if (hold is { } held)
            {
                if (failed is null || failed.Delivered) AfterKey(held.Count, deadline);
                // A key refused after the save, as when its caller cut the press off and cancelled it, wrote nothing.
                // A hold it added would outlive the session's release, which may have run already, and keep every
                // later one from restoring.
                else if (held.Added) Unhold(holder);
            }

            return failed is null ? pressed! : throw failed;
        }
        finally
        {
            Keys.Release();
        }
    }

    /// <summary>
    /// Waits for the Copy or Cut another session in the process is pressing to end its watch, in time for this
    /// press's refusal to reach the caller before <paramref name="deadline"/>.
    /// </summary>
    private static void Turn(Deadline deadline)
    {
        var until = deadline.Minus(Actions.AnswerMargin);
        while (!Keys.Wait(0))
        {
            if (until.Expired) throw Failure.Refused(Codes.Timeout, "press: another session's Copy or Cut was still going, so nothing was sent");
            Thread.Sleep(Poll);
        }
    }

    /// <summary>
    /// Waits, up to <see cref="WriteWait"/>, for the app to write the pasteboard after the key, and records the
    /// write. A key that copied nothing (no selection) writes nothing, and the pasteboard keeps the user's items. The
    /// wait ends in time for the press's answer to reach the caller before <paramref name="deadline"/>: one cut off
    /// there reads as a key that may not have landed.
    /// </summary>
    private static void AfterKey(nint before, Deadline deadline)
    {
        var board = General();
        var until = Deadline.Earlier(Deadline.In(WriteWait), deadline.Minus(Actions.AnswerMargin));
        while (true)
        {
            var now = ChangeCount(board);
            if (now != before)
            {
                Wrote(before, now);
                return;
            }

            if (until.Expired) return;
            Thread.Sleep(Poll);
        }
    }

    /// <summary>
    /// Ends <paramref name="holder"/>'s hold on the general pasteboard: see <see cref="ReleaseHold"/>. Waits for a
    /// Copy or Cut in flight to end its watch first, so a write it is about to record is not dropped with the hold.
    /// </summary>
    internal static Released Release(uint holder)
    {
        Keys.Wait();
        try
        {
            return ReleaseHold(General(), holder);
        }
        finally
        {
            Keys.Release();
        }
    }
}

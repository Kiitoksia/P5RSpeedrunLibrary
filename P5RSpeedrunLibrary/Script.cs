using Reloaded.Hooks.Definitions.X86;

namespace P5RSpeedrunLibrary;

/// <summary>
/// The running flow script: its context (FlowCommandData) and the arguments of the command being run.
///
/// The global at 0x14293D008 holds the running script's context while a flow command handler runs. Context layout:
/// +0x00 procedure name (ASCII), +0x2C stack size, +0x30 argument types (byte per slot, 4 = int), +0x60 argument values
/// (8 bytes per slot; argument i is at slot stack size - i - 1), +0x1D8 return value (GET_COUNT and the like leave
/// their result there), +0x224 wait state (0 on a command's first call; the engine raises it while the command keeps
/// returning 0, so "call again until done" commands tell their first call by it).
///
/// Changing an argument in the context before the handler reads it is how the cuts shorten waits, fades and camera
/// moves (<see cref="FlowCall.SetArg"/>); script literals aren't tagged with type 4, so only the value is checked.
/// Game thread only.
/// </summary>
public static unsafe class Script
{
    public const int StackSizeOffset = 0x2C;
    public const int ArgTypesOffset = 0x30;
    public const int ArgDataOffset = 0x60;
    public const int MaxSlots = 0x2F;
    public const int ReturnValueOffset = 0x1D8;
    public const int WaitStateOffset = 0x224;

    /// <summary>CALL_EVENT's native handler, 0x140E287F0: <c>push rbx; sub rsp,20h; mov rax,[context global]</c> at +6.</summary>
    private const string CallEventPattern =
        "40 53 48 83 EC 20 48 8B 05 ?? ?? ?? ?? 33 DB 48 85 C0 74 2E 8B 88 24 02 00 00 85 C9 74 24 83 F9 02 7C 40";

    /// <summary>Reads int argument n of the running flow command (0x15520D890). Called, never patched.</summary>
    private const string GetIntArgPattern = "4C 8B 05 ?? ?? ?? ?? 41 8B 50 ?? 29 CA";

    [Function(CallingConventions.Fastcall)]
    private delegate int GetIntArgFn(byte index);

    private static GetIntArgFn? _getIntArg;

    /// <summary>The global holding the running script's context, or null if it wasn't found.</summary>
    public static IntPtr* ContextGlobal { get; private set; }

    /// <summary>CALL_EVENT's handler (where the context global was found), or zero.</summary>
    public static IntPtr CallEventHandler { get; private set; }

    public static bool Found => ContextGlobal != null && _getIntArg != null;

    public static void Init()
    {
        // The argument reader (never hooked) reads the same context global as CALL_EVENT (0x14293D008, both checked in
        // the executable 2026-12-02), so the global comes from it. CALL_EVENT's first bytes are gone once another mod
        // has hooked it (another mod using these helpers loaded first): then it's found by name.
        var getArg = Game.Find(GetIntArgPattern);
        if (getArg == IntPtr.Zero)
        {
            Game.Log("Script context: the argument reader wasn't found (unsupported game version?); everything that " +
                     "works on scripts is off.");
            return;
        }
        var global = (IntPtr*)Game.Rip(getArg, 3, 7);

        var callEvent = Game.Find(CallEventPattern);
        if (callEvent == IntPtr.Zero)
        {
            callEvent = FlowCommands.FindHandler("CALL_EVENT");
            Game.Log($"Script context: CALL_EVENT's bytes didn't match (hooked by another mod?); found by name at 0x{callEvent:X}.");
        }
        else if ((IntPtr*)Game.Rip(callEvent + 6, 3, 7) != global)
        {
            Game.Log("Script context: CALL_EVENT and the argument reader read different globals; using the reader's.");
        }

        CallEventHandler = callEvent;
        ContextGlobal = global;
        _getIntArg = Game.Hooks.CreateWrapper<GetIntArgFn>(getArg, out _);
    }

    /// <summary>The running script's context, or zero.</summary>
    public static IntPtr Current => ContextGlobal == null ? IntPtr.Zero : *ContextGlobal;

    /// <summary>Int argument <paramref name="index"/> of the running command, read by the game's own reader.</summary>
    public static int IntArg(byte index) => _getIntArg?.Invoke(index) ?? -1;

    /// <summary>Argument slot <paramref name="index"/> of the command running in <paramref name="context"/>, or null.</summary>
    public static long* Arg(IntPtr context, int index)
    {
        if (context == IntPtr.Zero)
            return null;
        int slot = *(int*)(context + StackSizeOffset) - index - 1;
        return slot is >= 0 and < MaxSlots ? (long*)(context + ArgDataOffset + slot * 8) : null;
    }

    public static bool ArgIs(IntPtr context, int index, long value)
    {
        var arg = Arg(context, index);
        return arg != null && *arg == value;
    }

    /// <summary>True on the first call of a "call again until done" command in <paramref name="context"/>.</summary>
    public static bool IsFirstCall(IntPtr context) => context != IntPtr.Zero && *(int*)(context + WaitStateOffset) == 0;

    /// <summary>True on the first call of the running "call again until done" command.</summary>
    public static bool FirstCall => IsFirstCall(Current);

    /// <summary>Name of the script procedure running in <paramref name="context"/> (first 40 bytes), or "?".</summary>
    public static string ProcedureName(IntPtr context)
    {
        if (context == IntPtr.Zero)
            return "?";
        var name = (byte*)context;
        int length = 0;
        while (length < 40 && name[length] is >= 0x20 and < 0x7F)
            length++;
        return length == 0 ? "?" : System.Text.Encoding.ASCII.GetString(name, length);
    }

    public static string ProcedureName() => ProcedureName(Current);

    /// <summary>Leaves <paramref name="value"/> as the result of the command running in <paramref name="context"/>,
    /// the way the game's handlers do (+0x1D8, result type byte +0x5F = 0 for an int), for a handler that doesn't run
    /// the command and returns 1: a choice answered without showing it.</summary>
    public static void SetResult(IntPtr context, long value)
    {
        if (context == IntPtr.Zero)
            return;
        *(byte*)(context + 0x5F) = 0;
        *(long*)(context + ReturnValueOffset) = value;
    }
}

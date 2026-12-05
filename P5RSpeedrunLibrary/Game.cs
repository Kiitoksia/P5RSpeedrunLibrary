using System.Diagnostics;
using Reloaded.Hooks.Definitions.X86;
using Reloaded.Memory.Sigscan;
using IReloadedHooks = Reloaded.Hooks.ReloadedII.Interfaces.IReloadedHooks;

namespace P5RSpeedrunLibrary;

/// <summary>
/// What every part of the mod shares: the hooks library, the log, and finding code in the game's module.
/// Set up once by the mod's entry point (<see cref="Init"/>) before any part is created.
///
/// Addresses in comments are build 15515071 (Steam). Everything is found by byte pattern or by flow command name at
/// startup; a part whose code isn't found logs it and stays off.
/// </summary>
public static unsafe class Game
{
    private static Scanner? _scanner;

    /// <summary>A game task's update: the task, and the frame's dt in seconds (xmm1). Returns 0 to keep running,
    /// -1 to end the task.</summary>
    [Function(CallingConventions.Fastcall)]
    public delegate long TaskUpdate(IntPtr task, float dt);

    public static IReloadedHooks Hooks { get; private set; } = null!;

    /// <summary>Base address and size of P5R.exe in memory.</summary>
    public static IntPtr Base { get; private set; }
    public static long Size { get; private set; }

    private static Action<string> _log = _ => { };

    public static void Init(IReloadedHooks hooks, Action<string> log)
    {
        Hooks = hooks;
        _log = log;
        var module = Process.GetCurrentProcess().MainModule!;
        Base = module.BaseAddress;
        Size = module.ModuleMemorySize;
        _scanner = new Scanner((byte*)Base, module.ModuleMemorySize);
    }

    public static void Log(string message) => _log(message);

    /// <summary>The event task's update, 0x140E2A2C0 (data = [task+0x48]); hooked by both ChapterSkip and
    /// ActivitySpeed.</summary>
    public const string EventUpdatePattern =
        "48 89 4C 24 08 53 56 57 41 54 48 81 EC A8 0C 00 00 48 8B 79 48 4C 8B E1 48 8D 0D ?? ?? ?? ?? " +
        "0F 29 B4 24 80 0C 00 00 0F 28 F1 E8";

    /// <summary>Addresses already found, by pattern. The scanner reads live code, so once a part hooks a function its
    /// first bytes are a jump and a second scan for the same pattern would fail: later parts get the first address.</summary>
    private static readonly Dictionary<string, IntPtr> _found = new();

    /// <summary>Address of the first match of <paramref name="pattern"/> ("48 8B ?? ..."), or zero.</summary>
    public static IntPtr Find(string pattern)
    {
        lock (_found)
        {
            if (_found.TryGetValue(pattern, out var known))
                return known;
            var result = Scanner.FindPattern(pattern);
            var address = result.Found ? Base + result.Offset : IntPtr.Zero;
            if (address != IntPtr.Zero)
                _found[pattern] = address;
            return address;
        }
    }

    /// <summary>Address of the first match of <paramref name="pattern"/> after <paramref name="start"/>, or zero.</summary>
    public static IntPtr Find(string pattern, IntPtr start)
    {
        var result = Scanner.FindPattern(pattern, (int)(start - Base));
        return result.Found ? Base + result.Offset : IntPtr.Zero;
    }

    /// <summary>The address a RIP-relative operand points at: the instruction at <paramref name="instruction"/> has its
    /// disp32 at <paramref name="dispOffset"/> and is <paramref name="length"/> bytes long. E.g.
    /// <c>mov rax,[rip+disp32]</c> (48 8B 05): Rip(at, 3, 7); <c>cmp byte [rip+disp32],imm8</c> (80 3D): Rip(at, 2, 7).</summary>
    public static IntPtr Rip(IntPtr instruction, int dispOffset, int length) =>
        instruction + length + *(int*)(instruction + dispOffset);

    /// <summary>Target of the <c>call rel32</c> or <c>jmp rel32</c> at <paramref name="instruction"/> (E8/E9 byte).</summary>
    public static IntPtr CallTarget(IntPtr instruction) => Rip(instruction, 1, 5);

    public static bool InModule(long address) => address > (long)Base && address < (long)Base + Size;

    /// <summary>Compares code at <paramref name="address"/> with <paramref name="expected"/> (null = any byte), as a
    /// check that a function found another way looks as expected.</summary>
    public static bool Matches(IntPtr address, params byte?[] expected)
    {
        var bytes = (byte*)address;
        for (int i = 0; i < expected.Length; i++)
            if (expected[i] is { } b && bytes[i] != b)
                return false;
        return true;
    }

    private static Scanner Scanner =>
        _scanner ?? throw new InvalidOperationException("Game.Init wasn't called");
}

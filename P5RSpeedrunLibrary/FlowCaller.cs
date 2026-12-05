using System.Runtime.InteropServices;
using Reloaded.Hooks.Definitions.X86;

namespace P5RSpeedrunLibrary;

/// <summary>
/// Calls flow command handlers (BIT_ON, BIT_OFF, SET_COUNT) with our own int arguments, so state changes go through
/// the game's own code. Same technique as the P5R Archipelago mod's FlowFunctionWrapper: point the global script
/// context at a temporary context holding the arguments, call the handler, restore the context.
///
/// Script context layout (FlowCommandData): +0x2C stack size, +0x1D8 return value, +0x30 argument types (byte, 4 = int),
/// +0x60 argument values (8 bytes each). Argument i sits at stack index (stack size - i - 1).
/// Game thread only (call it from inside a flow command hook).
/// </summary>
public unsafe class FlowCaller
{
    private const int ContextSize = 0x400;
    private const int StackSizeOffset = Script.StackSizeOffset;
    private const int ArgTypesOffset = Script.ArgTypesOffset;
    private const int ArgDataOffset = Script.ArgDataOffset;
    private const byte IntType = 4;
    /// <summary>Where a command like GET_COUNT leaves its result (long).</summary>
    private const int ReturnValueOffset = Script.ReturnValueOffset;

    [Function(CallingConventions.Fastcall)]
    private delegate int FlowCommand();

    private readonly IntPtr* _contextGlobal;
    private readonly IntPtr _tempContext;
    private readonly Dictionary<string, FlowCommand> _commands = new();

    public FlowCaller(params string[] names)
    {
        _contextGlobal = Script.ContextGlobal;
        _tempContext = Marshal.AllocHGlobal(ContextSize);
        foreach (var name in names)
        {
            var handler = FlowCommands.FindHandler(name);
            if (handler == IntPtr.Zero || _contextGlobal == null)
            {
                Game.Log($"{name} handler not found; what needs it is off.");
                continue;
            }

            _commands[name] = Game.Hooks.CreateWrapper<FlowCommand>(handler, out _);
        }
    }

    public bool Has(string name) => _commands.ContainsKey(name);

    /// <summary>True if every command passed to the constructor was found.</summary>
    public bool HasAll(params string[] names) => names.All(Has);

    /// <summary>Calls a command and returns the value it leaves in the context (e.g. GET_COUNT).</summary>
    public long CallResult(string name, params int[] args)
    {
        Call(name, args);
        return *(long*)(_tempContext + ReturnValueOffset);
    }

    public void Call(string name, params int[] args)
    {
        SetArgs(_tempContext, args);
        Invoke(name, _tempContext);
    }

    /// <summary>For "call again until done" commands that keep their state in the context (ADD_PC_ALL_PARAM keeps
    /// its stat screen task at +0x268): a separate context that is kept between calls. <paramref name="args"/> starts
    /// the command (clears the context and sets them); null calls it again as it is. Returns the handler's result
    /// (1 = done).</summary>
    public int CallKeep(string name, int[]? args)
    {
        if (args != null)
            SetArgs(_keepContext, args);
        return Invoke(name, _keepContext);
    }

    private const int WaitStateOffset = Script.WaitStateOffset;

    /// <summary>Like <see cref="CallKeep"/>, for commands that tell their first call from later ones by the script's
    /// wait state ([context + 0x224], 0 on the first call; the script engine raises it while a command returns 0).
    /// CMM_RANKUP starts its task when it is 0, and otherwise returns 1 once the task is gone.</summary>
    public int CallKeepWaiting(string name, int[]? args)
    {
        if (args != null)
            SetArgs(_keepContext, args);
        else
            *(int*)(_keepContext + WaitStateOffset) = 1;
        return Invoke(name, _keepContext);
    }

    private readonly IntPtr _keepContext = Marshal.AllocHGlobal(ContextSize);

    /// <summary>Calls a command that takes no arguments in a script's own context (state the command keeps in its
    /// context lands in that script's): MSG_WND_DSP opening the window a cut scene's choice is asked in. Returns the
    /// handler's result (1 = done).</summary>
    public int CallIn(string name, IntPtr context) => Invoke(name, context);

    private static void SetArgs(IntPtr context, int[] args)
    {
        new Span<byte>((void*)context, ContextSize).Clear();
        int stackSize = 1 + args.Length;
        *(int*)(context + StackSizeOffset) = stackSize;
        for (int i = 0; i < args.Length; i++)
        {
            int slot = stackSize - i - 1;
            *(byte*)(context + ArgTypesOffset + slot) = IntType;
            *(long*)(context + ArgDataOffset + slot * 8) = args[i];
        }
    }

    private int Invoke(string name, IntPtr context)
    {
        var command = _commands[name];
        var saved = *_contextGlobal;
        *_contextGlobal = context;
        try
        {
            return command();
        }
        finally
        {
            *_contextGlobal = saved;
        }
    }
}

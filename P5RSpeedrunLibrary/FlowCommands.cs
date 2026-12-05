using System.Text;

namespace P5RSpeedrunLibrary;

/// <summary>
/// Finds flow command handlers by name in the game's command table, at runtime.
///
/// The table is a list of 24-byte entries (handler, argument count, name pointer), e.g. CALL_EVENT at 0x141932510.
/// Some handlers are obfuscated jump stubs, so byte patterns don't work for them; the name does.
/// </summary>
public static class FlowCommands
{
    private static readonly Dictionary<string, IntPtr> Found = new();

    /// <summary>Handler address of the named command, or zero.</summary>
    public static unsafe IntPtr FindHandler(string name)
    {
        if (Found.TryGetValue(name, out var known))
            return known;

        // The name as a whole C string: a 0 byte before and after.
        var nameAddress = Game.Find(ToPattern([0, .. Encoding.ASCII.GetBytes(name), 0]));
        var handler = IntPtr.Zero;
        if (nameAddress != IntPtr.Zero)
        {
            var entryField = Game.Find(ToPattern(BitConverter.GetBytes((long)nameAddress + 1)));
            if (entryField != IntPtr.Zero)
            {
                var entry = entryField - 16;
                long address = *(long*)entry;
                long argc = *(long*)(entry + 8);
                if (argc is >= 0 and <= 16 && Game.InModule(address))
                    handler = FollowJumpStubs((IntPtr)address);
            }
        }

        Found[name] = handler;
        return handler;
    }

    /// <summary>Obfuscated handlers are a <c>jmp rel32</c> followed by junk bytes. Hooking the stub makes the hook
    /// library relocate the junk, which broke FLD_SMP_EVENT_BEGIN and crashed the game (2026-11-14). Follow the
    /// jumps to the real function.</summary>
    private static unsafe IntPtr FollowJumpStubs(IntPtr address)
    {
        for (int i = 0; i < 4 && *(byte*)address == 0xE9; i++)
        {
            var target = Game.CallTarget(address);
            if (!Game.InModule((long)target))
                break;
            address = target;
        }

        return address;
    }

    private static string ToPattern(byte[] bytes) => string.Join(' ', bytes.Select(b => b.ToString("X2")));
}

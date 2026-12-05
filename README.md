# P5RSpeedrunLibrary

Helpers shared by the Persona 5 Royal (PC) mods Persona5CSR and Palace%:

- `Game`: the hooks library, the log, finding code in P5R.exe by byte pattern.
- `FlowCommands`, `FlowHooks`, `FlowCaller`: flow script commands found by name, hooked (one hook per command,
  shared by every part) and called with our own arguments.
- `Script`: the running script's context and arguments.
- `GameText`: text drawn with the game's own text API.

Each mod references `P5RSpeedrunLibrary/P5RSpeedrunLibrary.csproj` from a checkout beside its own
(`C:\Projects\P5RSpeedrunLibrary` next to `C:\Projects\Persona5CSR`).

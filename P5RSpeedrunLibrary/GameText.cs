using System.Runtime.InteropServices;
using System.Text;
using Reloaded.Hooks.Definitions.X86;

namespace P5RSpeedrunLibrary;

/// <summary>
/// Draws text on screen with the game's own text API, for the mod's own labels (the title screen
/// version, a menu's lines). Game thread only: call <see cref="Prepare"/> from a task update every frame until it returns true, then
/// <see cref="Make"/> text objects and <see cref="Draw"/> them every frame they should show.
///
/// The game still has its developers' font sample (task "sample_bitmap_font", created by 0x141570700, update
/// 0x1415707F0), unused but intact, and it shows the whole text API:
/// <list type="bullet">
/// <item>0x1401E27B0(int params[3], char* path): a font object; params[0] is the type ([font+0x30]). The file loads in
/// the background (0x1401E2870 -> 0x1401E29B0); 0x1401E2400(font) is true once it has.</item>
/// <item>0x1401E2F50(font, utf8 text, 0): a text object (one glyph per character; glyphs are cached per font by
/// code, 0x1401E2470, so making the same characters again reuses their textures).</item>
/// <item>0x1401E37B0(text, x, y, z): its position; 0x1401E37A0(text, uint* rgba): its colour.</item>
/// <item>0x1401E33E0(layer, text): draws it this frame (the sample uses layer 0x2B, every update), at scale 1.0
/// (movss xmm2, 1.0; jmp 0x1401E33F0, which takes the scale in xmm2).</item>
/// </list>
/// Glyphs: type 1 is a stub (0x14023F1D0 returns 0), type 2 reads a .gbf (the only one, sample/FontTest.gbf, has
/// only 0-9, A, B and Japanese), and type 3 (0x1401E3820) takes characters up to 0x7F from the debug ASCII font
/// texture (global 0x142530750) — tried first: every glyph came out as a solid white box (2026-11-20). For other
/// characters type 3 reads its font data ([font+0x38], which its load only copies, 0x1401E29B0): big-endian u32 glyph
/// count at +4, width +8, height +0xC, two extra metrics at +0x10/+0x14 (0 here), the sorted u16 codes at +0x18 (each
/// character goes through 0x1401DCC60(code, 0), a Unicode-to-game-code table, then a binary search), then one bit per
/// pixel for every glyph in turn, MSB first; it builds an RGBA texture per glyph (0 or 0xFFFFFFFF per pixel). So we
/// load the sample's file as type 3 (it isn't read), point [font+0x38] at a bitmap font of our own (5x7 glyphs in 6x9
/// cells, each pixel a <see cref="Pixel"/>-square block so it is drawn scaled down, sharp, rather than up, blurry),
/// and write the text in full-width characters (U+FF01.., U+3000) so it takes that path.
/// </summary>
public static unsafe class GameText
{
    /// <summary>The sample task's states 1-4, 0x14157082C in build 15515071: lea rdx,[path]; params {2, 0x20, 0x20};
    /// call font create; ...; call loaded; ...; call text create; ...; call set position; ...; call set colour; ...;
    /// mov ecx,2Bh; call draw. Unique in the executable.</summary>
    private const string SamplePattern =
        "48 8D 15 ?? ?? ?? ?? C7 44 24 20 02 00 00 00 48 8D 4C 24 20 C7 44 24 24 20 00 00 00 C7 44 24 28 20 00 00 00 " +
        "E8 ?? ?? ?? ?? 48 89 43 08 33 C0 C7 03 02 00 00 00 48 83 C4 30 5B C3 48 8B 4B 08 E8 ?? ?? ?? ?? 84 C0 74 B0 " +
        "C7 03 03 00 00 00 33 C0 48 83 C4 30 5B C3 48 8B 4B 08 48 8D 15 ?? ?? ?? ?? 45 33 C0 E8 ?? ?? ?? ?? " +
        "F3 0F 10 15 ?? ?? ?? ?? 0F 57 DB F3 0F 10 0D ?? ?? ?? ?? 48 8B C8 48 89 43 10 E8 ?? ?? ?? ?? 48 8B 4B 10 " +
        "48 8D 54 24 40 C7 44 24 40 FF 80 80 FF E8 ?? ?? ?? ?? 33 C0 C7 03 04 00 00 00 48 83 C4 30 5B C3 " +
        "48 8B 53 10 B9 2B 00 00 00 E8";

    private const int PathLea = 0x00;
    private const int FontCreateCall = 0x24;
    private const int FontLoadedCall = 0x3F;
    private const int TextCreateCall = 0x64;
    private const int SetPositionCall = 0x83;
    private const int SetColourCall = 0x99;
    private const int DrawCall = 0xB5;

    /// <summary>The type-3 glyph function, 0x1401E3820: push rbx; push rsi; push rdi; sub rsp,30h; mov rdi,r8;
    /// mov esi,edx; cmp edx,7Fh; jbe ...; ...; call 0x1401DCC60 (Unicode to game code). Unique.</summary>
    private const string GlyphPattern =
        "40 53 56 57 48 83 EC 30 49 8B F8 8B F2 83 FA 7F 0F 86 ?? ?? ?? ?? 48 89 6C 24 50 33 D2 48 8B 69 38 8B CE " +
        "4C 89 6C 24 28 E8";
    private const int CodeCall = 0x28;

    private const int FontType = 3;
    private const int FontDataOffset = 0x38;
    private const int Layer = 0x2B; // the sample's
    private const int CellWidth = 6, CellHeight = 9;

    /// <summary>Each font pixel is a Pixel x Pixel block in the glyph textures; a scale of 1 / Pixel draws a 6x9
    /// cell at its natural size. The title version is drawn at 3 / Pixel.</summary>
    public const int Pixel = 6;

    /// <summary>5x7 glyphs (top-left of a 6x9 cell).</summary>
    private static readonly Dictionary<char, string[]> Glyphs = new()
    {
        ['0'] = [" ### ", "#   #", "#  ##", "# # #", "##  #", "#   #", " ### "],
        ['1'] = ["  #  ", " ##  ", "  #  ", "  #  ", "  #  ", "  #  ", " ### "],
        ['2'] = [" ### ", "#   #", "    #", "   # ", "  #  ", " #   ", "#####"],
        ['3'] = ["#####", "   # ", "  #  ", "   # ", "    #", "#   #", " ### "],
        ['4'] = ["   # ", "  ## ", " # # ", "#  # ", "#####", "   # ", "   # "],
        ['5'] = ["#####", "#    ", "#### ", "    #", "    #", "#   #", " ### "],
        ['6'] = ["  ## ", " #   ", "#    ", "#### ", "#   #", "#   #", " ### "],
        ['7'] = ["#####", "    #", "   # ", "  #  ", " #   ", " #   ", " #   "],
        ['8'] = [" ### ", "#   #", "#   #", " ### ", "#   #", "#   #", " ### "],
        ['9'] = [" ### ", "#   #", "#   #", " ####", "    #", "   # ", " ##  "],
        ['.'] = ["     ", "     ", "     ", "     ", "     ", " ##  ", " ##  "],
        [':'] = ["     ", " ##  ", " ##  ", "     ", " ##  ", " ##  ", "     "],
        ['-'] = ["     ", "     ", "     ", "#####", "     ", "     ", "     "],
        [' '] = ["     ", "     ", "     ", "     ", "     ", "     ", "     "],
        ['A'] = [" ### ", "#   #", "#   #", "#####", "#   #", "#   #", "#   #"],
        ['B'] = ["#### ", "#   #", "#   #", "#### ", "#   #", "#   #", "#### "],
        ['C'] = [" ### ", "#   #", "#    ", "#    ", "#    ", "#   #", " ### "],
        ['D'] = ["#### ", "#   #", "#   #", "#   #", "#   #", "#   #", "#### "],
        ['E'] = ["#####", "#    ", "#    ", "#### ", "#    ", "#    ", "#####"],
        ['F'] = ["#####", "#    ", "#    ", "#### ", "#    ", "#    ", "#    "],
        ['G'] = [" ### ", "#   #", "#    ", "# ###", "#   #", "#   #", " ####"],
        ['H'] = ["#   #", "#   #", "#   #", "#####", "#   #", "#   #", "#   #"],
        ['I'] = [" ### ", "  #  ", "  #  ", "  #  ", "  #  ", "  #  ", " ### "],
        ['J'] = ["  ###", "   # ", "   # ", "   # ", "   # ", "#  # ", " ##  "],
        ['K'] = ["#   #", "#  # ", "# #  ", "##   ", "# #  ", "#  # ", "#   #"],
        ['L'] = ["#    ", "#    ", "#    ", "#    ", "#    ", "#    ", "#####"],
        ['M'] = ["#   #", "## ##", "# # #", "# # #", "#   #", "#   #", "#   #"],
        ['N'] = ["#   #", "#   #", "##  #", "# # #", "#  ##", "#   #", "#   #"],
        ['O'] = [" ### ", "#   #", "#   #", "#   #", "#   #", "#   #", " ### "],
        ['P'] = ["#### ", "#   #", "#   #", "#### ", "#    ", "#    ", "#    "],
        ['Q'] = [" ### ", "#   #", "#   #", "#   #", "# # #", "#  # ", " ## #"],
        ['R'] = ["#### ", "#   #", "#   #", "#### ", "# #  ", "#  # ", "#   #"],
        ['S'] = [" ####", "#    ", "#    ", " ### ", "    #", "    #", "#### "],
        ['T'] = ["#####", "  #  ", "  #  ", "  #  ", "  #  ", "  #  ", "  #  "],
        ['U'] = ["#   #", "#   #", "#   #", "#   #", "#   #", "#   #", " ### "],
        ['V'] = ["#   #", "#   #", "#   #", "#   #", "#   #", " # # ", "  #  "],
        ['W'] = ["#   #", "#   #", "#   #", "# # #", "# # #", "# # #", " # # "],
        ['X'] = ["#   #", "#   #", " # # ", "  #  ", " # # ", "#   #", "#   #"],
        ['Y'] = ["#   #", "#   #", " # # ", "  #  ", "  #  ", "  #  ", "  #  "],
        ['Z'] = ["#####", "    #", "   # ", "  #  ", " #   ", "#    ", "#####"],
        ['a'] = ["     ", "     ", " ### ", "    #", " ####", "#   #", " ####"],
        ['e'] = ["     ", "     ", " ### ", "#   #", "#####", "#    ", " ### "],
        ['n'] = ["     ", "     ", "# ## ", "##  #", "#   #", "#   #", "#   #"],
        ['o'] = ["     ", "     ", " ### ", "#   #", "#   #", "#   #", " ### "],
        ['r'] = ["     ", "     ", "# ## ", "##  #", "#    ", "#    ", "#    "],
        ['s'] = ["     ", "     ", " ####", "#    ", " ### ", "    #", "#### "],
        // The rest of the lowercase letters and some punctuation (title lines with a name and version, like
        // "Palace% 0.1.0 | name [HASH]"). Letters with descenders sit on the line: there are only 7 rows.
        ['b'] = ["#    ", "#    ", "# ## ", "##  #", "#   #", "#   #", "#### "],
        ['c'] = ["     ", "     ", " ### ", "#    ", "#    ", "#   #", " ### "],
        ['d'] = ["    #", "    #", " ## #", "#  ##", "#   #", "#   #", " ####"],
        ['f'] = ["  ## ", " #  #", " #   ", "###  ", " #   ", " #   ", " #   "],
        ['g'] = ["     ", " ####", "#   #", "#   #", " ####", "    #", " ### "],
        ['h'] = ["#    ", "#    ", "# ## ", "##  #", "#   #", "#   #", "#   #"],
        ['i'] = ["  #  ", "     ", " ##  ", "  #  ", "  #  ", "  #  ", " ### "],
        ['j'] = ["   # ", "     ", "  ## ", "   # ", "   # ", "#  # ", " ##  "],
        ['k'] = ["#    ", "#    ", "#  # ", "# #  ", "##   ", "# #  ", "#  # "],
        ['l'] = [" ##  ", "  #  ", "  #  ", "  #  ", "  #  ", "  #  ", " ### "],
        ['m'] = ["     ", "     ", "## # ", "# # #", "# # #", "#   #", "#   #"],
        ['p'] = ["     ", "     ", "#### ", "#   #", "#### ", "#    ", "#    "],
        ['q'] = ["     ", "     ", " ## #", "#  ##", " ####", "    #", "    #"],
        ['t'] = [" #   ", " #   ", "###  ", " #   ", " #   ", " #  #", "  ## "],
        ['u'] = ["     ", "     ", "#   #", "#   #", "#   #", "#  ##", " ## #"],
        ['v'] = ["     ", "     ", "#   #", "#   #", "#   #", " # # ", "  #  "],
        ['w'] = ["     ", "     ", "#   #", "#   #", "# # #", "# # #", " # # "],
        ['x'] = ["     ", "     ", "#   #", " # # ", "  #  ", " # # ", "#   #"],
        ['y'] = ["     ", "     ", "#   #", "#   #", " ####", "    #", " ### "],
        ['z'] = ["     ", "     ", "#####", "   # ", "  #  ", " #   ", "#####"],
        ['%'] = ["##   ", "##  #", "   # ", "  #  ", " #   ", "#  ##", "   ##"],
        ['|'] = ["  #  ", "  #  ", "  #  ", "  #  ", "  #  ", "  #  ", "  #  "],
        ['('] = ["   # ", "  #  ", " #   ", " #   ", " #   ", "  #  ", "   # "],
        [')'] = [" #   ", "  #  ", "   # ", "   # ", "   # ", "  #  ", " #   "],
        ['['] = [" ### ", " #   ", " #   ", " #   ", " #   ", " #   ", " ### "],
        [']'] = [" ### ", "   # ", "   # ", "   # ", "   # ", "   # ", " ### "],
        ['/'] = ["    #", "    #", "   # ", "  #  ", " #   ", "#    ", "#    "],
        [','] = ["     ", "     ", "     ", "     ", " ##  ", "  #  ", " #   "],
        ['\''] = ["  #  ", "  #  ", " #   ", "     ", "     ", "     ", "     "],
        ['!'] = ["  #  ", "  #  ", "  #  ", "  #  ", "  #  ", "     ", "  #  "],
        ['?'] = [" ### ", "#   #", "    #", "   # ", "  #  ", "     ", "  #  "],
        ['+'] = ["     ", "  #  ", "  #  ", "#####", "  #  ", "  #  ", "     "],
        ['_'] = ["     ", "     ", "     ", "     ", "     ", "     ", "#####"],
    };

    [Function(CallingConventions.Fastcall)] private delegate IntPtr FontCreateFn(int* parameters, byte* path);
    [Function(CallingConventions.Fastcall)] private delegate byte FontLoadedFn(IntPtr font);
    [Function(CallingConventions.Fastcall)] private delegate IntPtr TextCreateFn(IntPtr font, byte* text, int zero);
    [Function(CallingConventions.Fastcall)] private delegate void SetPositionFn(IntPtr text, float x, float y, float z);
    [Function(CallingConventions.Fastcall)] private delegate void SetColourFn(IntPtr text, uint* colour);
    [Function(CallingConventions.Fastcall)] private delegate void DrawFn(int layer, IntPtr text, float scale);
    [Function(CallingConventions.Fastcall)] private delegate ushort GameCodeFn(int unicode, int fallback);

    private static FontCreateFn? _fontCreate;
    private static FontLoadedFn? _fontLoaded;
    private static TextCreateFn? _textCreate;
    private static SetPositionFn? _setPosition;
    private static SetColourFn? _setColour;
    private static DrawFn? _draw;
    private static GameCodeFn? _gameCode;
    private static IntPtr _path;
    private static bool _initialised, _found, _failed, _built;
    private static IntPtr _font;
    /// <summary>Characters the font has (the others are drawn as spaces).</summary>
    private static readonly HashSet<char> Available = new();

    /// <summary>Finds the API (once). False if it isn't there; then nothing is ever drawn.</summary>
    public static bool Init()
    {
        if (_initialised)
            return _found;
        _initialised = true;
        var sample = Game.Find(SamplePattern);
        var glyph = Game.Find(GlyphPattern);
        if (sample == IntPtr.Zero || glyph == IntPtr.Zero)
        {
            Game.Log("Game text: the font sample or glyph function wasn't found; no text drawn.");
            return false;
        }
        var drawOne = Game.CallTarget(sample + DrawCall);
        if (!Game.Matches(drawOne, 0xF3, 0x0F, 0x10, 0x15, null, null, null, null, 0xE9))
        {
            Game.Log("Game text: the text draw entry isn't as expected; no text drawn.");
            return false;
        }

        var hooks = Game.Hooks;
        _path = Game.Rip(sample + PathLea, 3, 7);
        _fontCreate = hooks.CreateWrapper<FontCreateFn>((long)Game.CallTarget(sample + FontCreateCall), out _);
        _fontLoaded = hooks.CreateWrapper<FontLoadedFn>((long)Game.CallTarget(sample + FontLoadedCall), out _);
        _textCreate = hooks.CreateWrapper<TextCreateFn>((long)Game.CallTarget(sample + TextCreateCall), out _);
        _setPosition = hooks.CreateWrapper<SetPositionFn>((long)Game.CallTarget(sample + SetPositionCall), out _);
        _setColour = hooks.CreateWrapper<SetColourFn>((long)Game.CallTarget(sample + SetColourCall), out _);
        _gameCode = hooks.CreateWrapper<GameCodeFn>((long)Game.CallTarget(glyph + CodeCall), out _);
        // The sample calls the scale-1 entry (movss xmm2,[1.0]; jmp scaled): use the jmp's target to pass a scale.
        _draw = hooks.CreateWrapper<DrawFn>((long)Game.Rip(drawOne + 8, 1, 5), out _);
        _found = true;
        Game.Log($"Game text: font sample at 0x{sample:X}, glyph function at 0x{glyph:X}.");
        return true;
    }

    /// <summary>Makes the font (first call) and returns true once it can be used. Game thread, every frame.</summary>
    public static bool Prepare()
    {
        if (_built)
            return true;
        if (_failed || !Init())
            return false;
        if (_font == IntPtr.Zero)
        {
            int* parameters = stackalloc int[3] { FontType, 0x20, 0x20 };
            _font = _fontCreate!(parameters, (byte*)_path);
            if (_font == IntPtr.Zero)
                _failed = true;
            return false;
        }
        if (_fontLoaded!(_font) == 0)
            return false;
        _built = BuildFont();
        _failed = !_built;
        return _built;
    }

    /// <summary>A text object for <paramref name="text"/> (characters the font lacks become spaces), at (x, y) in
    /// <paramref name="colour"/> (0xAABBGGRR as the sample uses it: 0xFFFFFFFF is white). Zero if it couldn't be
    /// made. Its memory isn't freed (the game keeps no list of it; a few hundred bytes each).</summary>
    public static IntPtr Make(string text, float x, float y, uint colour = 0xFFFFFFFF)
    {
        if (!_built)
            return IntPtr.Zero;
        var full = string.Concat(text.Select(c => char.ConvertFromUtf32(FullWidthCode(Available.Contains(c) ? c : ' '))));
        var bytes = Encoding.UTF8.GetBytes(full + "\0");
        var memory = Marshal.AllocHGlobal(bytes.Length); // kept: the text object may point into it
        Marshal.Copy(bytes, 0, memory, bytes.Length);
        var made = _textCreate!(_font, (byte*)memory, 0);
        if (made == IntPtr.Zero)
            return IntPtr.Zero;
        _setPosition!(made, x, y, 0f);
        _setColour!(made, &colour);
        return made;
    }

    /// <summary>Draws a text object this frame. <paramref name="scale"/> 1 is a 6x9 cell per character in the game's
    /// screen units (the title version uses 3).</summary>
    public static void Draw(IntPtr text, float scale)
    {
        if (_built && text != IntPtr.Zero)
            _draw!(Layer, text, scale / Pixel);
    }

    /// <summary>Replaces the font's data with a type-3 bitmap font of <see cref="Glyphs"/>.</summary>
    private static bool BuildFont()
    {
        var entries = new List<(ushort Code, string[] Rows)>();
        foreach (var (c, rows) in Glyphs)
        {
            ushort code = _gameCode!(FullWidthCode(c), 0);
            if (code == 0 || entries.Any(e => e.Code == code))
            {
                Game.Log($"Game text: U+{FullWidthCode(c):X4} ('{c}') has no game code of its own; left out.");
                continue;
            }
            entries.Add((code, rows));
            Available.Add(c);
        }
        if (!Available.Contains(' '))
        {
            Game.Log("Game text: no space; no text drawn.");
            return false;
        }
        entries.Sort((a, b) => a.Code.CompareTo(b.Code));

        int width = CellWidth * Pixel, height = CellHeight * Pixel;
        int count = entries.Count, bitsPerGlyph = width * height;
        int dataStart = 0x18 + 2 * count;
        int size = dataStart + (count * bitsPerGlyph + 7) / 8;
        var data = new byte[size];
        WriteBig(data, 0x04, count);
        WriteBig(data, 0x08, width);
        WriteBig(data, 0x0C, height);
        for (int i = 0; i < count; i++)
        {
            data[0x18 + 2 * i] = (byte)(entries[i].Code >> 8);
            data[0x18 + 2 * i + 1] = (byte)entries[i].Code;
            var rows = entries[i].Rows;
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int fy = y / Pixel, fx = x / Pixel;
                if (fy >= rows.Length || fx >= rows[fy].Length || rows[fy][fx] != '#')
                    continue;
                int bit = i * bitsPerGlyph + y * width + x;
                data[dataStart + bit / 8] |= (byte)(0x80 >> (bit % 8));
            }
        }

        var block = Marshal.AllocHGlobal(size); // kept for the font's lifetime (the game's)
        Marshal.Copy(data, 0, block, size);
        *(IntPtr*)(_font + FontDataOffset) = block;
        Game.Log($"Game text: font ready ({count} glyphs).");
        return true;
    }

    private static void WriteBig(byte[] data, int offset, int value)
    {
        data[offset] = (byte)(value >> 24);
        data[offset + 1] = (byte)(value >> 16);
        data[offset + 2] = (byte)(value >> 8);
        data[offset + 3] = (byte)value;
    }

    /// <summary>The full-width form of an ASCII character (U+3000 for space), so the glyph function doesn't take
    /// its ASCII path.</summary>
    private static int FullWidthCode(char c) => c == ' ' ? 0x3000 : 0xFF01 + (c - '!');
}

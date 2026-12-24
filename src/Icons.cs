using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Ironkeep;

/// <summary>One of Ironkeep's pixel drawings. An alert puts a warning mark in its corner.</summary>
public record Art(string Name, bool Alert = false);

public static class Icons
{
    /// <summary>Reads an app's icon from a path like "C:\app\app.exe,0". Null when there isn't one.</summary>
    public static ImageSource? For(string? from)
    {
        if (string.IsNullOrWhiteSpace(from)) return null;
        var path = Environment.ExpandEnvironmentVariables(from.Trim()).Trim('"');
        var index = 0;
        if (path.LastIndexOf(',') is > 0 and var comma && int.TryParse(path[(comma + 1)..], out index)) path = path[..comma].Trim().Trim('"');
        if (!Trust.IsLocal(path) || !File.Exists(path)) return null;
        try
        {
            if (SHDefExtractIcon(path, index, 0, out var icon, IntPtr.Zero, 48) != 0 || icon == IntPtr.Zero) return null;
            try
            {
                var image = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                image.Freeze(); // so it can cross from the background thread
                return image;
            }
            finally { _ = DestroyIcon(icon); }
        }
        catch (Exception e) when (e is COMException or ArgumentException or EntryPointNotFoundException) { Log.Error("icon", e); return null; }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHDefExtractIconW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int SHDefExtractIcon(string file, int index, uint flags, out IntPtr large, IntPtr small, uint size);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool DestroyIcon(IntPtr icon);

    // Drawn on a 16 by 16 grid. Eight columns means the right half mirrors the left.
    // # outline, + body, o highlight, a accent, g green, y amber, r red
    static readonly Dictionary<string, string> drawings = new()
    {
        ["camera"] = "........ ........ ....#### ...#++++ .####### #+++++++ #+oo+### #+++##aa #+++#aao #+++#aoo #+++#aaa #+++##aa #++++### #+++++++ .####### ........",
        ["graphics"] = "................ ................ ##.............. #.############## #.#++++++++++++# #.#+####++####+# #.##aooa##aooa## #.##oaao##oaao## #.##oaao##oaao## #.##aooa##aooa## #.#+####++####+# #.#++++++++++++# #.############## #...yyyyyy.yy... #............... ................",
        ["sound"] = "................ ......##........ .....#+#...a.... ....#++#....a... .####++#.a..a... #+++++#..a..a.a #+++++#...a.a.a #+oo++#...a.a.a #+oo++#...a.a.a #+++++#...a.a.a #+++++#..a..a.a .####++#.a..a... ....#++#....a... .....#+#...a.... ......##........ ................",
        ["wifi"] = "........ ........ ...##### .##+++++ #++##### #+#..... .#..#### ...#++++ ..#+#### ...#.... ......## .....#aa .....#aa ......## ........ ........",
        ["bluetooth"] = "................ ....########.... ...#aaaaaaaa#... ..#aaaoaaaaaa#.. ..#aaaooaaaaa#.. ..#aoaoaoaaaa#.. ..#aaooaaoaaa#.. ..#aaaooaaaaa#.. ..#aaaooaaaaa#.. ..#aaooaaoaaa#.. ..#aoaoaoaaaa#.. ..#aaaooaaaaa#.. ..#aaaoaaaaaa#.. ...#aaaaaaaa#... ....########.... ................",
        ["printer"] = "........ ...##### ...#oooo ...#oooo ...#oooo .####### #+++++++ #+++++++ #++##### #+#ooooo #+#o#### .##ooooo ..#o#### ..#ooooo ..###### ........",
        ["keyboard"] = "........ ........ ........ ######## #+++++++ #+o+o+o+ #+++++++ #+o+o+o+ #+++++++ #+o+oooo #+++++++ ######## ........ ........ ........ ........",
        ["mouse"] = "........ .....### ....#++# ...#+++# ...#+++a ...#+++a ...#+++# ...##### ...#++++ ...#++++ ...#++++ ...#++++ ...#++++ ....#+++ .....### ........",
        ["monitor"] = "........ ######## #aaaaaaa #aooaaaa #aoaaaaa #aaaaaaa #aaaaaaa #aaaaaaa #aaaaaaa ######## ......#+ ......#+ ....#### ....#### ........ ........",
        ["disk"] = "........ ..###### .#++++++ .#+oo+++ .#++++## .#+++#oo .#++#ooo .#++#oo# .#++#oo# .#++#ooo .#+++#oo .#++++## .#++++++ .#+a++++ ..###### ........",
        ["finger"] = "........ .....### ...##... ..#..### .#.##... .#.#..## #.#..#.. #.#.#..# #.#.#.#. #.#.#.#. #.#.#.#a ..#.#.#a .#..#.#a ....#.#. ...#..#. ........",
        ["battery"] = "................ ................ ................ ................ .#############.. #+++++++++++++#. #+gg+gg+gg+++### #+gg+gg+gg+++#+# #+gg+gg+gg+++#+# #+gg+gg+gg+++### #+++++++++++++#. .#############.. ................ ................ ................ ................",
        ["usb"] = "........ .....### .....#oo .....#o# .....#oo ....#### ....#+++ ....#+++ ....#++a ....#+++ ....#+++ .....#++ ......## .......# .......# .......#",
        ["chip"] = "...#..#. ...#..#. ..###### ###+++++ ..#+#### ..#+#aaa ###+#aoo ..#+#aoa ..#+#aoa ###+#aoo ..#+#aaa ..#+#### ###+++++ ..###### ...#..#. ...#..#.",
        ["windows"] = "................ .aaaaaa..aaaaaa. .aaaaaa..aaaaaa. .aoaaaa..aoaaaa. .aaaaaa..aaaaaa. .aaaaaa..aaaaaa. .aaaaaa..aaaaaa. ................ ................ .aaaaaa..aaaaaa. .aaaaaa..aaaaaa. .aoaaaa..aoaaaa. .aaaaaa..aaaaaa. .aaaaaa..aaaaaa. .aaaaaa..aaaaaa. ................",
        ["game"] = "................ ................ ................ ...####..####... ..#++++##++++#.. .#++#++++++y++#. .#+###++++g+r+#. #+++#++++++a+++# #++++++++++++++# #+++++####+++++# #++++#....#++++# #+++#......#+++# .###........###. ................ ................ ................",
        ["shield"] = "........ .....### .####aaa .#aaaaaa .#aooaaa .#aoaaaa .#aoaaaa .#aaaaaa .#aaaaaa .#aaaaaa ..#aaaaa ..#aaaaa ...#aaaa ....#aaa .....##a .......#",
        ["wall"] = "................ ................ ################ #rrrr#rrrrr#rrr# #rorr#rorrr#ror# ################ #rr#rrrrr#rrrrr# #ro#rorrr#rorrr# ################ #rrrr#rrrrr#rrr# #rorr#rorrr#ror# ################ #rr#rrrrr#rrrrr# ################ ................ ................",
        ["app"] = "........ ........ .####### .#aaaaaa .####### .#++++++ .#+ooo++ .#++++++ .#+ooooo .#++++++ .#+ooooo .#++++++ .####### ........ ........ ........",
        ["ghost"] = "........ .....### ...##ooo ..#ooooo ..#ooooo .#oo##oo .#oo##oo .#oooooo .#oooooo .#oooooo .#oooooo .#oooooo .#oooooo .#oo##oo ..##..## ........",
        ["broom"] = "................ .............##. ............#+#. ...........#+#.. ..........#+#... .........#+#.... ....##.#+#..... ...#aa#+#...... ..#aaaa#....... .#yaaaaa#...... #yyyaaaa#...... #yyyyaa#....... .#yyyyy#....... ..#yyy#........ ...###.......... ................",
        ["globe"] = "........ .....### ...##a#a ..#aa#aa .#aaa#aa .#aa#aaa .####### #aa#aaaa #aa#aaaa .####### .#aa#aaa .#aaa#aa ..#aa#aa ...##a#a .....### ........",
        ["bin"] = "........ ......## ......#. ..###### ..#+++++ ..###### ...#++++ ...#+#+# ...#+#+# ...#+#+# ...#+#+# ...#+#+# ...#+#+# ...#++++ ....#### ........",
        ["linux"] = "........ .....### ....#### ....#o## ....#o#o ....##yy ....#yyy ...##ooo ..##oooo ..#ooooo .##ooooo .##ooooo .##ooooo ..yyoooo .yyyy##o .yyyy.##",
        ["photo"] = "................ ................ .##############. .#oooooooooooo#. .#oaaaaaaaaaao#. .#oaaaaaaayyao#. .#oaaaaaaayyao#. .#oaaaaaaaaaao#. .#oaaagaaaaaao#. .#oaagggaagaao#. .#oagggggggggo#. .#oggggggggggo#. .#oooooooooooo#. .##############. ................ ................",
        ["film"] = "................ ................ ################ #o##o##oo##o##o# ################ #++++++++++++++# #+++++oo+++++++# #+++++oooo+++++# #+++++oooooo+++# #+++++oooo+++++# #+++++oo+++++++# #++++++++++++++# ################ #o##o##oo##o##o# ################ ................",
        ["paper"] = "................ ...########..... ...#ooooooo##... ...#ooooooo#o#.. ...#ooooooo####. ...#oooooooooo#. ...#o######ooo#. ...#oooooooooo#. ...#o########o#. ...#oooooooooo#. ...#o########o#. ...#oooooooooo#. ...#o#####oooo#. ...#oooooooooo#. ...############. ................",
        ["folder"] = "................ ................ .#####.......... #yyyyy#......... #yyyyyy########. #yyyyyyyyyyyyyy# #oooooooooooooo# #yyyyyyyyyyyyyy# #yyyyyyyyyyyyyy# #yyyyyyyyyyyyyy# #yyyyyyyyyyyyyy# #yyyyyyyyyyyyyy# .##############. ................ ................ ................",
        ["plug"] = "........ ....##.. ....##.. ....##.. ...##### ...#++++ ...#+oo+ ...#++++ ...#++++ ....#+++ .....#++ ......## .......# .......# .......# ........",
        ["key"] = "................ ................ ...####......... ..#yyyy#........ .#yy##yy#....... .#y#..#y######## .#y#..#yyyyyyyy# .#yy##yy###y#y## ..#yyyy#..#y#y#. ...####....#.#.. ................ ................ ................ ................ ................ ................",
        ["box"] = "........ .......# .....##a ...##aaa .##aaaaa .#o#aaaa .#+o##aa .#+++o#a .#++++o# .#+++++o .#+++++o .##++++o ...##++o .....##o .......# ........",
        ["keep"] = "........ .##..##. .#+##+## .#+++++o .####### ..#+++++ ..#o++++ ..#+++## ..#++#aa ..#++#aa ..#+++++ ..#+++## ..#o+#yy ..#++#yy .####### ........",
        ["flag"] = "................ ...#............ ...#aa.......... ...#aaaa......... ...#aaaaaaa..... ...#aaaaaaaaaa.. ...#aaaaaaa..... ...#aaaa......... ...#aa.......... ...#............ ...#............ ...#............ ...#............ ..###........... .#+++#.......... .#####..........",
    };
    public static IEnumerable<string> Names => drawings.Keys;

    /// <summary>The drawing as 16 rows of 16. An unknown name gives the plain app window.</summary>
    public static string[] Rows(string name) => [.. (drawings.TryGetValue(name, out var d) ? d : drawings["app"]).Split(' ')
        .Select(r => r.Length == 8 ? r + new string([.. r.Reverse()]) : r.PadRight(16, '.')[..16])];
}

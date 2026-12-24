using System.IO;
using System.Security.Cryptography;

namespace Ironkeep;

/// <summary>Makes passwords on this PC with Windows' own secure random numbers. They're never saved or logged.</summary>
public class Generator : Observable
{
    // The EFF's list of 7,776 easy words. CC BY 3.0, Electronic Frontier Foundation.
    static readonly Lazy<string[]> words = new(() =>
    {
        using var stream = typeof(Generator).Assembly.GetManifestResourceStream("words.txt")!;
        return new StreamReader(stream).ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    });
    // No look-alikes such as l, 1, O and 0.
    const string Letters = "abcdefghjkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789!@#$%&*-_=+?";

    bool phrase = true;
    int count = 6;

    public Generator()
    {
        Shorter = new("Shorter", () => { count = Math.Max(phrase ? 4 : 12, count - (phrase ? 1 : 2)); Make(); });
        Longer = new("Longer", () => { count = Math.Min(phrase ? 10 : 64, count + (phrase ? 1 : 2)); Make(); });
        Again = new("New", Make);
        Copy = new("Copy", () => { Host.CopySecret(Value); Host.Notify("Copied. It stays out of clipboard history"); }, true);
        Make();
    }

    public Press Kind { get; private set; } = null!; // set by Make
    public Press Shorter { get; }
    public Press Longer { get; }
    public Press Again { get; }
    public Press Copy { get; }
    public string Value { get; private set; } = "";
    public string Length => phrase ? $"{count} words" : $"{count} characters";
    public double Bits => count * Math.Log2(phrase ? words.Value.Length : Letters.Length);
    public Status Look => Bits >= 70 ? Status.Good : Status.Attention;
    public string Strength => $"{(Bits >= 100 ? "Very strong" : Bits >= 70 ? "Strong" : "Fine for a site, short for a vault")}, {Bits:0} bits";

    void Make()
    {
        Value = phrase
            ? string.Join('-', Enumerable.Range(0, count).Select(_ => words.Value[RandomNumberGenerator.GetInt32(words.Value.Length)]))
            : RandomNumberGenerator.GetString(Letters, count);
        Kind = new(phrase ? "Use random characters" : "Use words", () => { phrase = !phrase; count = phrase ? 6 : 20; Make(); });
        Changed(null);
    }
}

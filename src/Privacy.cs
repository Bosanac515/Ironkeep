using System.Globalization;
using Microsoft.Win32;

namespace Ironkeep;

public record RegValue(string Key, string Name, int On, int Off);

/// <summary>One Windows privacy switch: how to read it, turn it on or off, and whether a policy controls it.</summary>
public record PrivacySwitch(string Id, string Title, string Detail, bool? WhenAbsent, params RegValue[] Values)
{
    public bool NeedsAdmin => Values[0].Key.StartsWith("HKEY_LOCAL_MACHINE", StringComparison.Ordinal);
    public (string Key, string Name, Func<int, bool?> Sharing)? Policy { get; init; }

    static int? Read(string key, string name) => Reg.Get(key, name) as int?;

    // A policy can exist without deciding anything, so null means "still up to you".
    bool? Forced => Policy is { } p && Read(p.Key, p.Name) is { } n ? p.Sharing(n) : null;

    public bool Managed => Forced is not null;

    /// <summary>True when it's sharing, false when it's off, null when Windows never recorded a choice.</summary>
    public bool? Sharing
    {
        get
        {
            if (Forced is { } forced) return forced;
            var states = Values.Select(v => Read(v.Key, v.Name) is { } n ? IsOn(v, n) : WhenAbsent).ToList();
            return states.Contains(true) ? true : states.Contains(null) ? null : false;
        }
    }

    // Diagnostic data has levels: 0 and 1 are required data only, 2 and 3 add optional data.
    static bool IsOn(RegValue v, int n) => v.On > v.Off + 1 ? n > v.Off : n != v.Off;

    public int?[] Current() => [.. Values.Select(v => Read(v.Key, v.Name))];
    public int?[] Target(bool on) => [.. Values.Select(v => (int?)(on ? v.On : v.Off))];

    /// <summary>For switches in your own account. The machine-wide one goes through <see cref="Admin"/>.</summary>
    public void Write(int?[] numbers)
    {
        if (NeedsAdmin) throw new InvalidOperationException($"{Id} needs admin rights.");
        for (var i = 0; i < Values.Length; i++)
        {
            var (key, name, _, _) = Values[i];
            if (numbers[i] is { } n) Registry.SetValue(key, name, n, RegistryValueKind.DWord);
            else using (var k = Registry.CurrentUser.OpenSubKey(key["HKEY_CURRENT_USER\\".Length..], writable: true)) k?.DeleteValue(name, false);
        }
    }

    public static string? Text(int? n) => n?.ToString(CultureInfo.InvariantCulture);
    public static int? Parse(string? s) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
}

public static class Privacy
{
    const string Me = @"HKEY_CURRENT_USER\Software\Microsoft\";
    const string Mine = Me + @"Windows\CurrentVersion\";
    const string Suggest = Mine + "ContentDeliveryManager";
    const string Policies = @"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\";

    /// <summary>Windows ties Smart App Control to this one, so it's never scored, suggested or ticked for you.</summary>
    public const string Diagnostics = "diagnostics";

    public static readonly PrivacySwitch[] All =
    [
        new(Diagnostics, "Optional diagnostic data", "Sends Microsoft extra details about how you use your PC, including apps and websites. Without it, Smart App Control can't be turned back on.", null,
            new RegValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "AllowTelemetry", 3, 1))
            { Policy = (Policies + "DataCollection", "AllowTelemetry", n => n > 1) },
        new("ad-id", "Advertising ID", "Lets apps recognize you to show personalized ads.", null,
            new RegValue(Mine + "AdvertisingInfo", "Enabled", 1, 0))
            { Policy = (Policies + "AdvertisingInfo", "DisabledByGroupPolicy", n => n == 1 ? false : null) },
        new("offers", "Personalized offers", "Uses your diagnostic data to show tips, ads and recommendations.", null,
            new RegValue(Mine + "Privacy", "TailoredExperiencesWithDiagnosticDataEnabled", 1, 0)),
        new("typing", "Typing and handwriting history", "Builds a personal dictionary from what you type and write.", null,
            new RegValue(Me + "InputPersonalization", "RestrictImplicitTextCollection", 0, 1),
            new RegValue(Me + "InputPersonalization", "RestrictImplicitInkCollection", 0, 1)),
        new("speech", "Online speech recognition", "Sends your voice to Microsoft when an app uses online speech.", false,
            new RegValue(Me + @"Speech_OneCore\Settings\OnlineSpeechPrivacy", "HasAccepted", 1, 0)),
        new("launches", "App launch tracking", "Remembers which apps you open to sort Start and search results.", true,
            new RegValue(Mine + @"Explorer\Advanced", "Start_TrackProgs", 1, 0)),
        new("language", "Language list for websites", "Lets websites see which languages you use.", true,
            new RegValue(@"HKEY_CURRENT_USER\Control Panel\International\User Profile", "HttpAcceptLanguageOptOut", 0, 1)),
        new("suggestions", "Suggested content in Settings", "Shows Microsoft's suggestions inside the Settings app.", null,
            new RegValue(Suggest, "SubscribedContent-338393Enabled", 1, 0),
            new RegValue(Suggest, "SubscribedContent-353694Enabled", 1, 0),
            new RegValue(Suggest, "SubscribedContent-353696Enabled", 1, 0)),
        new("tips", "Tips and suggestions", "Shows notifications with tips about Windows.", null,
            new RegValue(Suggest, "SubscribedContent-338389Enabled", 1, 0)),
        new("silent-apps", "Suggested apps", "Lets Windows add promoted apps on its own.", null,
            new RegValue(Suggest, "SilentInstalledAppsEnabled", 1, 0)),
        new("start-ads", "Suggestions in the Start menu", "Puts promoted apps, websites and tips in Start.", true,
            new RegValue(Mine + @"Explorer\Advanced", "Start_IrisRecommendations", 1, 0)),
        new("explorer-ads", "Ads in File Explorer", "Shows offers for OneDrive and other Microsoft services while you browse files.", true,
            new RegValue(Mine + @"Explorer\Advanced", "ShowSyncProviderNotifications", 1, 0)),
        new("lock-ads", "Tips on the lock screen", "Shows fun facts, tips and offers before you sign in.", null,
            new RegValue(Suggest, "RotatingLockScreenOverlayEnabled", 1, 0),
            new RegValue(Suggest, "SubscribedContent-338387Enabled", 1, 0)),
    ];

    /// <summary>Finds a switch by its id, here or among the gaming ones. Anything else in the history file is refused.</summary>
    public static PrivacySwitch? Find(string? id) => All.Concat(Games.Switches).Append(Speed.Transparency).FirstOrDefault(s => s.Id == id);
}

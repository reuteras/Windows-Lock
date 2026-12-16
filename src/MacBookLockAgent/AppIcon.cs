using System.Reflection;

namespace MacBookLockAgent;

/// <summary>
/// The app icon (assets/AppIcon/AppIcon.ico, embedded), at the sizes Windows asks for. The .ico holds
/// simplified art for 16 to 24 px, so the notification area gets a padlock that stays readable.
/// The icons live for the whole process and are never disposed.
/// </summary>
internal static class AppIcon
{
    /// <summary>Notification area: the system small-icon size, which follows the display scale.</summary>
    public static Icon Small { get; } = Load(SystemInformation.SmallIconSize);

    /// <summary>Window title bars and Alt+Tab.</summary>
    public static Icon Window { get; } = Load(SystemInformation.IconSize);

    private static Icon Load(Size size)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("AppIcon.ico")
            ?? throw new InvalidOperationException("AppIcon.ico is not embedded in the assembly.");
        return new Icon(stream, size);
    }
}

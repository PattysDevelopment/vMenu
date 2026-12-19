namespace vMenu.Enhanced.Data.Configuration.Settings;

public static class MenuAppearance
{
    public static readonly StringSetting Skin = new("vMenu.Enhanced.MenuAppearance.Skin")
    {
        Description =
            "Choose a default theme: 'graphite', 'default', 'gold', 'green', 'red', 'gta', 'dark' or 'cartoon'. You can also choose any plugin-added theme here.",
        Default = "graphite",
    };

    public static readonly StringSetting TitleAlignment = new("vMenu.Enhanced.MenuAppearance.TitleAlignment")
    {
        Description =
            "Where the title sits on the banner: 'left', 'center' or 'right'.",
        Default = "left",
    };

    public static readonly BoolSetting HeaderGlare = new("vMenu.Enhanced.MenuAppearance.HeaderGlare")
    {
        Description = "Enables or disables the Globe in the menu header and the glare effect, like GTA Online's interaction menu.",
        Default = true,
    };

    public static readonly StringSetting Logo = new("vMenu.Enhanced.MenuAppearance.Logo")
    {
        Description =
            "Your server's logo, shown next to the menu title by the 'graphite' theme. Use a path inside one of your resources like 'my-assets/logo.png', or a full https:// url. Leave empty for vMenu's own logo.",
        Default = "",
    };
}

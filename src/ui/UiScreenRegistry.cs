using BusDriver.UI.Loading;
using BusDriver.UI.Menus;
using BusDriver.UI.MissionSelect;
using BusDriver.UI.Options;

namespace BusDriver.UI;

/// <summary>
/// Single place where the port's M1 screens are registered with the <see cref="UiRouter"/>
/// (docs/ui-development-plan.md §2.1/§5 M1).
///
/// <para><see cref="UiRoot"/> calls <see cref="RegisterInto"/> before showing the initial screen, so
/// the debug console (<c>ui &lt;screen&gt;</c>) and menu navigation can open every screen by name
/// without the router knowing about concrete screen classes. The initial screen follows the milestone:
/// M0 used <see cref="PlaceholderScreen"/>, M1 starts at the main menu. The M2 mission select and the
/// M3 HUD/pause screens are registered here when they land.</para>
///
/// <para>Registration is idempotent: each screen's <c>RegisterInto</c> just writes its lazy factory into
/// the router dictionary, so calling this twice only replaces a factory with an equivalent one.</para>
/// </summary>
public static class UiScreenRegistry {
    /// <summary>Screen the game starts on (M1: main menu).</summary>
    public const string InitialScreen = MainMenuScreen.ScreenKey;

    /// <summary>Screen ids registered for the current milestone (main, intro, options, M2 screens).</summary>
    public static readonly string[] RegisteredScreens = {
        MainMenuScreen.ScreenKey,
        IntroScreen.ScreenKey,
        OptionsScreen.ScreenKey,
        MissionSelectScreen.ScreenKey,
        LoadingScreen.ScreenKey,
    };

    /// <summary>Registers every screen factory with <paramref name="router"/>.</summary>
    public static void RegisterInto(UiRouter router) {
        if (router == null) {
            return;
        }
        MainMenuScreen.RegisterInto(router);
        IntroScreen.RegisterInto(router);
        OptionsScreen.RegisterInto(router);
        // Mission select needs the launch handshake attached before the first card is pressed.
        router.Register(MissionSelectScreen.ScreenKey, () => {
            var screen = new MissionSelectScreen();
            screen.MissionChosen += entry => MissionLaunchFlow.Launch(entry);
            return screen;
        });
        LoadingScreen.RegisterInto(router);
        MissionLaunchFlow.Attach(router);
    }

    /// <summary>Creates the startup screen (main menu; kept as a factory so the router owns lifetimes).</summary>
    public static UiScreen CreateInitialScreen() => new MainMenuScreen();
}

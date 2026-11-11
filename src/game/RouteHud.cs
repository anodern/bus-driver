using BusDriver.UI.Hud;

namespace BusDriver.Game;

/// <summary>
/// Compatibility wrapper kept for the gameplay scene and the existing route self-tests.
///
/// <para>The M3 in-game HUD is implemented by <see cref="GameHudView"/>
/// (docs/ui-development-plan.md §5 M3): it renders the same information from a
/// <c>GameHudSnapshot</c> view model, updates labels only when values change and localizes every
/// visible string through the L10n catalog (English fallbacks inline). The scene still constructs
/// <c>new RouteHud { Controller = … }</c>, so this type only keeps the historical name and the
/// controller field reachable for callers; M4 replaces the mission-result block with the dedicated
/// results screen.</para>
/// </summary>
public partial class RouteHud : GameHudView { }

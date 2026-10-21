namespace BusDriver.Core.fs.units {
    /// <summary>
    /// Maps an SII unit class name (e.g. <c>mission</c>) to a concrete <see cref="Unit"/>.
    /// <para>
    /// The mapping is injected into <see cref="SiiNunit"/> so the engine-independent layer can parse
    /// the units it understands without pulling in the Godot-coupled units used by the runtime
    /// (cameras, UI). See <see cref="CoreUnitFactory"/> for the headless projection and
    /// <c>GameUnitFactory</c> (Godot side) for the full runtime mapping.
    /// </para>
    /// </summary>
    public interface IUnitFactory {
        Unit Create(string className);
    }
}

using System.Collections.Generic;

namespace BusDriver.Core.fs.units {
    /// <summary>
    /// Structural placeholder for an SII unit class the caller does not need to interpret.
    /// Its <see cref="Init"/> is a no-op so a headless scan can enumerate unit names and raw
    /// fields of unrelated classes (e.g. the vehicle/engine units in a vehicle SII file) without
    /// failing. Callers that need a given class must type-check it explicitly; this placeholder is
    /// never a silent substitute for a class a loader requires.
    /// </summary>
    public sealed class UnknownClassUnit : Unit {
        readonly string _className;

        public UnknownClassUnit(string className) {
            _className = className;
        }

        public override string ClassName => _className;

        public override void Init(Dictionary<string, Unit> unit) {
        }
    }
}

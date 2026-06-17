using System;
using System.Collections.Generic;

namespace BusDriver.Core.fs {

    [AttributeUsage(
        AttributeTargets.Class |
        AttributeTargets.Field |
        AttributeTargets.Property,
        AllowMultiple = true)]
    public class UnitValue: Attribute {
        public string Name { get; }

        public UnitValue(string name) {
            Name = name;
        }
    }
}

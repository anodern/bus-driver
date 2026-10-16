using System;
using System.Collections.Generic;


namespace BusDriver.Core.fs {
    public class FsException: System.Exception {
        public FsException() { }

        public FsException(string message) : base(message) { }

        public FsException(string message, Exception innerException) : base(message, innerException) { }
    }
}

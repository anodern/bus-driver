using System.Collections.Generic;

namespace BusDriver.Core.fs.units {
    public class BusLineData: Unit {
        public override string ClassName => "bus_line_data";

        /// <summary>MBD 节点索引；-1 表示缺失或非法。原版时刻表只持久化该字段。</summary>
        public int nodeIndex = -1;

        public bool HasNodeIndex => nodeIndex >= 0;

        public override void Init(Dictionary<string, Unit> unit) {
            nodeIndex = GetOptionalInt("node_index") ?? -1;
        }
    }
}

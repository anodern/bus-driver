using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BusDriver.Core.fs.units {
    public class ActorBehindCamera: Unit {
        //public override string ClassName => "actor_behind_camera";
        public override string ClassName => "actor_behind_camera";
        public string positionClose;
        public string directionClose;
        public string positionFar;
        public string directionFar;
        public string interpolationSpeed;
        public string speedRange;

        public override void Init(Dictionary<string, Unit> unit) {
            //throw new NotImplementedException();
            
        }
    }
}

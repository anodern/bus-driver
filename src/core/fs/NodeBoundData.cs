using System.IO;


namespace BusDriver.Core.fs {
    public struct NodeBoundData {
        public Vec3 bound1;
        public float bound1A;
        public float bound1B;
        public Vec3 bound2;
        public float bound2A;
        public float bound2B;
        
        public NodeBoundData(BinaryReader br) {
            bound1 = Util.ReadVector3(br);
            bound1A = br.ReadSingle();
            bound1B = br.ReadSingle();
            bound2 = Util.ReadVector3(br);
            bound2A = br.ReadSingle();
            bound2B = br.ReadSingle();
        }
        
        public void Write(BinaryWriter bw) {
            Util.WriteVector3(bw, bound1);
            bw.Write(bound1A);
            bw.Write(bound1B);
            
            Util.WriteVector3(bw, bound2);
            bw.Write(bound2A);
            bw.Write(bound2B);
        }
    }
}

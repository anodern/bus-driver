using BusDriver.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;


namespace BusDriver.Core.fs {
    public class PddFile {
        public static PddFile[] prefabs;
        public const uint fileHead = 0x0F;
        public int nodeCount;
        public int curveCount;
        public int unCount;
        public int lightCount;
        public int terCount;
        public int terVarCount;
        public int un2Count;
        public int endDataCount;

        public int nodeOffset;
        public int curveOffset;
        public int unOffset;
        public int lightOffset;
        public int terOffset;
        public int terNorOffset;
        public int terVarOffset;
        public int un2Offset;
        public int endDataOffset;
        public PNode[] node;
        public Curve[] curve;
        public Light[] light;
        public TerrainPoint[] terrainPoint;

        private BinaryReader br;
        public PddFile(string path) {
            br = FsIO.OpenBinaryReader(path);
            if(br.ReadUInt32()!=fileHead) CoreLog.Error("PDD文件格式错误:"+path);
            nodeCount = br.ReadInt32();
            curveCount = br.ReadInt32();
            unCount = br.ReadInt32();
            lightCount = br.ReadInt32();
            terCount = br.ReadInt32();
            terVarCount = br.ReadInt32();
            un2Count = br.ReadInt32();
            endDataCount = br.ReadInt32();

            nodeOffset = br.ReadInt32();
            curveOffset = br.ReadInt32();
            unOffset = br.ReadInt32();
            lightOffset = br.ReadInt32();
            terOffset = br.ReadInt32();
            terNorOffset = br.ReadInt32();
            terVarOffset = br.ReadInt32();
            un2Offset = br.ReadInt32();
            endDataOffset = br.ReadInt32();

            node = new PNode[nodeCount];
            for(int i = 0;i<nodeCount;i++) {
                node[i] = new PNode(br);
            }

            curve = new Curve[curveCount];
            for(int i = 0;i<curveCount;i++) {
                curve[i] = new Curve(br);
            }

            light = new Light[lightCount];
            for(int i = 0;i<lightCount;i++) {
                light[i] = new Light(br);
            }

            terrainPoint = ReadTerrainPoints(br);
            br.Close();
        }

        TerrainPoint[] ReadTerrainPoints(BinaryReader br) {
            int count = terCount > 0 ? terCount : un2Count;
            if (count <= 0) {
                return [];
            }

            int posOffset = terCount > 0 ? terOffset : terVarOffset;
            if (posOffset <= 0) {
                return [];
            }

            int norOffset = terNorOffset > 0 ? terNorOffset : posOffset + count * 12;
            if (terNorOffset == terVarOffset && terCount == 0) {
                norOffset = terVarOffset + count * 12;
            }

            br.BaseStream.Seek(posOffset, SeekOrigin.Begin);
            var points = new TerrainPoint[count];
            for (int i = 0; i < count; i++) {
                points[i].pos = Util.ReadVector3(br);
            }

            br.BaseStream.Seek(norOffset, SeekOrigin.Begin);
            for (int i = 0; i < count; i++) {
                points[i].normal = Util.ReadVector3(br);
            }

            return points;
        }

        public ReadOnlySpan<TerrainPoint> GetNodeTerrainPoints(int nodeIndex) {
            if (nodeIndex < 0 || nodeIndex >= node.Length || terrainPoint == null || terrainPoint.Length == 0) {
                return ReadOnlySpan<TerrainPoint>.Empty;
            }

            var pNode = node[nodeIndex];
            if (pNode.terrainPointCount <= 0) {
                return ReadOnlySpan<TerrainPoint>.Empty;
            }

            int start = pNode.terrainPointIndex;
            int end = start + pNode.terrainPointCount;
            if (start < 0 || end > terrainPoint.Length) {
                return ReadOnlySpan<TerrainPoint>.Empty;
            }

            return terrainPoint.AsSpan(start, pNode.terrainPointCount);
        }

        public struct TerrainPoint {
            public Vec3 pos;
            public Vec3 normal;
        }

        public class PNode {
            public int terrainPointIndex;
            public int terrainPointCount;
            public Vec3 pos;
            public Vec3 dir;
            //1280字节未知数据
            public int[] inLane;
            public int[] outLane;

            public PNode(BinaryReader br) {
                terrainPointIndex = br.ReadInt32();
                terrainPointCount = br.ReadInt32();
                pos = Util.ReadVector3(br);
                dir = Util.ReadVector3(br);
                br.BaseStream.Seek(1280, SeekOrigin.Current);
                inLane = new int[8];
                for(int i = 0; i<8; i++) {
                    inLane[i] = br.ReadInt32();
                }
                outLane = new int[8];
                for(int i = 0; i<8; i++) {
                    outLane[i] = br.ReadInt32();
                }
            }
        }
        public class Curve {
            public int uData0;
            public int uData1;
            public int uData2;
            public int uData3;
            public int uData4;
            public Vec3 startPos;
            public Vec3 endPos;
            public Vec3 startDir;
            public Vec3 endDir;
            public float length;
            public int[] next;
            public int[] prve;
            public int inCount;
            public int outCount;
            public int lightTime;

            public Curve(BinaryReader br) {
                uData0 = br.ReadInt32();
                uData1 = br.ReadInt32();
                uData2 = br.ReadInt32();
                uData3 = br.ReadInt32();
                uData4 = br.ReadInt32();
                startPos = Util.ReadVector3(br);
                endPos = Util.ReadVector3(br);
                startDir = Util.ReadVector3(br);
                endDir = Util.ReadVector3(br);
                length = br.ReadSingle();
                next = new int[4];
                for(int i = 0; i < 4; i++) {
                    next[i] = br.ReadInt32();
                }
                prve = new int[4];
                for(int i = 0; i < 4; i++) {
                    prve[i] = br.ReadInt32();
                }
                inCount = br.ReadInt32();
                outCount = br.ReadInt32();
                lightTime = br.ReadInt32();
            }
        }
        public class Light {
            public Vec3 pos;
            public Vec3 dir;
            public int uData0;
            public int lightNum;
            public Light(BinaryReader br) {
                pos = Util.ReadVector3(br);
                dir = Util.ReadVector3(br);
                uData0 = br.ReadInt32();
                lightNum = br.ReadInt32();
            }
        }
    }

}

using BusDriver.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;


namespace BusDriver.Core.fs {
    public class PmgFile {
        //header
        public byte version;  //0x11 = Bus Driver 2007, 0x12 = Scania TDS 2012 / newer SCS titles
        public byte[] signature;// = new byte[3];
        public int meshCount;
        public int groupCount;
        public int boneCount;
        public int locatorCount;

        public BoundInfo boundInfo;

        public int boneOffset;
        public int groupOffset;
        public int locaterOffset;
        public int meshOffset;
        public int locaterNameOffset;
        public int locaterNameSize;
        public int animBindsOffset;
        public int animBindsSize;
        public int vertixOffset;
        public int vertixSize;  //verts and norms
        public int uvOffset;    //uv and color
        public int uvSize;      //size of UVs and color buffer
        public int triangleOffset;
        public int triangleSize;
        //header|size 116
        public byte[] padding; //header.m_bone_offset - 116
        public Bone[] bones;   //bones[header.m_bone_count]
        public Group[] groups; //parts[header.m_part_count];
        public Locator[] locators;//locators[header.m_locator_count];
        public Mesh[] meshes;  //pieces[header.m_piece_count];

        public PmgFile(string path) {
            Read(FsIO.OpenBinaryReader(path));
        }
        
        public void Read(BinaryReader br) {
            version = br.ReadByte();
            signature = br.ReadBytes(3);
            meshCount = br.ReadInt32();
            groupCount = br.ReadInt32();
            boneCount = br.ReadInt32();
            locatorCount = br.ReadInt32();

            boundInfo = new BoundInfo(br);

            boneOffset = br.ReadInt32();
            groupOffset = br.ReadInt32();
            locaterOffset = br.ReadInt32();
            meshOffset = br.ReadInt32();
            locaterNameOffset = br.ReadInt32();
            locaterNameSize = br.ReadInt32();
            animBindsOffset = br.ReadInt32();
            animBindsSize = br.ReadInt32();
            vertixOffset = br.ReadInt32();
            vertixSize = br.ReadInt32();
            uvOffset = br.ReadInt32();
            uvSize = br.ReadInt32();
            triangleOffset = br.ReadInt32();
            triangleSize = br.ReadInt32();

            /*padding = new byte[boneOffset-116];
            bones = new Bone[boneCount];
            for(int i = 0;i<boneCount;i++) {
                bones[i] = new Bone(br);
            }*/

            br.BaseStream.Seek(groupOffset,SeekOrigin.Begin);
            groups = new Group[groupCount];
            for(int i = 0;i<groupCount;i++) {
                groups[i] = new Group(br);
            }

            br.BaseStream.Seek(locaterOffset,SeekOrigin.Begin);
            locators = new Locator[locatorCount];
            for(int i = 0;i<locatorCount;i++) {
                locators[i] = new Locator(br);
            }

            if (locaterNameSize > 0 && locaterNameOffset >= 0) {
                br.BaseStream.Seek(locaterNameOffset, SeekOrigin.Begin);
                byte[] nameBlock = br.ReadBytes(locaterNameSize);
                for (int i = 0; i < locators.Length; i++) {
                    locators[i].Name = ReadNameFromBlock(nameBlock, locators[i].nameOffset);
                }
            }

            br.BaseStream.Seek(meshOffset,SeekOrigin.Begin);
            meshes = new Mesh[meshCount];
            for(int i = 0;i<meshCount;i++) {
                meshes[i] = new Mesh(br, version);
            }

            for(int i = 0;i<meshCount;i++) {
                meshes[i].LoadVertix(br);
            }

            // The per-mesh bind table lives in the animation-bind block that starts at the first
            // mesh's `bind` offset; each mesh's weight part runs up to the next mesh's bind offset
            // (or the end of that block for the last mesh).
            long animBindsEnd = (long)animBindsOffset + animBindsSize;
            for(int i = 0;i<meshCount;i++) {
                long weightsEnd = animBindsEnd;
                for(int j = 0;j<meshCount;j++) {
                    if (j != i && meshes[j].bindOffset > meshes[i].bindBonesWeightOffset &&
                        meshes[j].bindOffset < weightsEnd) {
                        weightsEnd = meshes[j].bindOffset;
                    }
                }
                meshes[i].LoadBind(br, weightsEnd);
            }

            br.Close();
        }

        public class Bone {
            public Token name;
            public float[,] transform = new float[4,4];
            public float[,] transformReversed = new float[4,4];
            public Vec4 stretch;
            public Vec4 rotation;
            public Vec3 translation;
            public Vec3 scale;
            public float signOfDeterminantOfMatrix;
            public byte parent;//? bone_id m_parent;
            public byte[] pad = new byte[3];//pad[3]
            public Bone(BinaryReader br) {
                name = new Token(br);
                transform[0,0] = br.ReadSingle();
                transform[0,1] = br.ReadSingle();
                transform[0,2] = br.ReadSingle();
                transform[0,3] = br.ReadSingle();
                transform[1,0] = br.ReadSingle();
                transform[1,1] = br.ReadSingle();
                transform[1,2] = br.ReadSingle();
                transform[1,3] = br.ReadSingle();
                transform[2,0] = br.ReadSingle();
                transform[2,1] = br.ReadSingle();
                transform[2,2] = br.ReadSingle();
                transform[2,3] = br.ReadSingle();
                transform[3,0] = br.ReadSingle();
                transform[3,1] = br.ReadSingle();
                transform[3,2] = br.ReadSingle();
                transform[3,3] = br.ReadSingle();

                transformReversed[0,0] = br.ReadSingle();
                transformReversed[0,1] = br.ReadSingle();
                transformReversed[0,2] = br.ReadSingle();
                transformReversed[0,3] = br.ReadSingle();
                transformReversed[1,0] = br.ReadSingle();
                transformReversed[1,1] = br.ReadSingle();
                transformReversed[1,2] = br.ReadSingle();
                transformReversed[1,3] = br.ReadSingle();
                transformReversed[2,0] = br.ReadSingle();
                transformReversed[2,1] = br.ReadSingle();
                transformReversed[2,2] = br.ReadSingle();
                transformReversed[2,3] = br.ReadSingle();
                transformReversed[3,0] = br.ReadSingle();
                transformReversed[3,1] = br.ReadSingle();
                transformReversed[3,2] = br.ReadSingle();
                transformReversed[3,3] = br.ReadSingle();

                stretch = Util.ReadVector4(br);
                rotation = Util.ReadVector4(br);
                translation = Util.ReadVector3(br);
                scale = Util.ReadVector3(br);
                signOfDeterminantOfMatrix = br.ReadSingle();

                parent = br.ReadByte();
                pad[0] = br.ReadByte();
                pad[1] = br.ReadByte();
                pad[2] = br.ReadByte();
            }
        }

        public class Group {
            public Token name;
            public int meshCount;  //amount of mesh
            public int meshID;     //first mesh
            public int locatorCount;//amount of nodes
            public int locatorID;  //first node
            public Group(BinaryReader br) {
                name = new Token(br);
                meshCount = br.ReadInt32();
                meshID = br.ReadInt32();
                locatorCount = br.ReadInt32();
                locatorID = br.ReadInt32();
            }
        }

        public class Locator {
            public Token name;
            public Vec3 position;//x,y,z
            public float scale;     //always 1.0f
            public Vec4 rotation;//quaternion
            public int nameOffset;  //offset to string buffer, or -1 if no name.

            /// <summary>
            /// Full locator name from the PMG name block (<see cref="locaterNameOffset"/>). Sign models
            /// store their overlay slot names here (<c>sign.city1_0</c>, <c>sign.arrow_1</c>, ...); the
            /// 8-byte <see cref="name"/> token is a truncated hash and is not usable for a lookup.
            /// Empty when the locator has no name block entry (<see cref="nameOffset"/> == -1).
            /// </summary>
            public string Name = "";

            public Locator(BinaryReader br) {
                name = new Token(br);
                position = Util.ReadVector3(br);
                scale = br.ReadSingle();
                rotation = Util.ReadVector4(br);
                nameOffset = br.ReadInt32();
            }
        }

        static string ReadNameFromBlock(byte[] block, int offset) {
            if (offset < 0 || offset >= block.Length) {
                return "";
            }
            int end = offset;
            while (end < block.Length && block[end] != 0) {
                end++;
            }
            return Encoding.ASCII.GetString(block, offset, end - offset);
        }

        public class Mesh {
            public uint triangleCount;
            public uint vertsCount;
            // v0x11: +0x08 bindStride; v0x12: +0x08/+0x0C unknown ints, +0x10 bindStride, +0x14 material.
            // `unint0` holds the bind stride for both versions (0 = static mesh, >0 = bone slots per vertex).
            public int unint0;
            public int unknownInt0;
            public int unknownInt1;

            public int material;

            public BoundInfo boundInfo;

            public int vertPositionOffset;
            public int vertNormalOffset;
            public int vertUVOffset;
            public int vertColorOffset;
            public int vertColor2Offset;
            public int vertTangentOffset;
            public int triangleOffset;
            public int bindOffset;
            public int bindBonesOffset;
            public int bindBonesWeightOffset;

            //顶点数据
            public Vec3[] vertex;
            public Vec3[] normal;
            public Vec2[] uv;
            public uint[] color;
            public ushort[] triangle;

            /// <summary>
            /// Per-vertex <b>bind group</b> index — the u16 array at <see cref="bindOffset"/>.
            /// Byte-verified on every animated model shipped (20 meshes / 9 PMGs): the array is exactly
            /// <c>2 * vertsCount</c> bytes and its values are the contiguous range <c>0…groupCount-1</c>.
            /// Empty when the mesh has no bind region (<see cref="bindOffset"/> == -1, the case for the
            /// ~1809 static meshes).
            /// </summary>
            public ushort[] bindGroups = Array.Empty<ushort>();

            /// <summary>
            /// <b>Bones per bind group</b> — the mesh's <c>unint0</c> field, which doubles as the stride
            /// of both the <see cref="bindBones"/> and <see cref="bindWeights"/> arrays. Verified: the
            /// two regions are exactly <c>BindGroupSlotCount * bindStride</c> bytes on 20/20 animated
            /// meshes (<c>unint0</c> is 1 for 17 of them and 2 / 5 for <c>heli.pmg</c> mesh1 /
            /// <c>flags.pmg</c>).
            /// </summary>
            public int bindStride;

            /// <summary>Number of distinct bind groups (the u16 array's maximum + 1).</summary>
            public int bindGroupSlotCount;

            /// <summary>
            /// Zero padding between the weight region and the next region. Always 0 or 2 and always
            /// landing on a 4-byte boundary (verified on 20/20).
            /// </summary>
            public int bindPadding;

            /// <summary>
            /// The <b>authoritative vertex→bone assignment</b>: <c>bindStride</c> bone indices per bind
            /// group, <c>0xFF</c> = unused slot. A vertex <c>v</c> in group <c>g = bindGroups[v]</c> is
            /// driven by <c>bindBones[g * bindStride + k]</c> with weight
            /// <c>bindWeights[g * bindStride + k] / 255</c>.
            ///
            /// <para>Byte-verified on all 20 animated meshes: the values are always bone indices (or
            /// 0xFF) below the model's bone count, and the corresponding <see cref="bindWeights"/> is 0
            /// exactly on the 0xFF slots.</para>
            /// </summary>
            public byte[] bindBones = Array.Empty<byte>();

            /// <summary>
            /// Weight bytes of the bind table, one per <see cref="bindBones"/> entry: the bone's
            /// influence <b>quantised to 1/255</b>. Verified: the used slots of every one of the 102
            /// shipped bind groups sum to <b>exactly 255</b> (101/102; the single exception is
            /// <c>waterpump.pmg</c> mesh0 group 1, which lists no bone at all and is therefore an
            /// unskinned (static) group). <c>0xFF</c> on a used slot means weight 1.0.
            /// </summary>
            public byte[] bindWeights = Array.Empty<byte>();

            /// <summary>Number of distinct bind groups present in <see cref="bindGroups"/>.</summary>
            public int BindGroupCount {
                get {
                    if (bindGroups.Length == 0) {
                        return 0;
                    }
                    int max = -1;
                    for (int i = 0; i < bindGroups.Length; i++) {
                        if (bindGroups[i] > max) {
                            max = bindGroups[i];
                        }
                    }
                    return max + 1;
                }
            }

            /// <summary>
            /// True when the mesh carries a fully decoded vertex→bone bind table (bind groups plus a
            /// bone/weight slot for every group). This is the model's own skinning authority; the
            /// geometric fallback in <see cref="PmgSkinBinding"/> is only for meshes without it.
            /// </summary>
            public bool HasBindTable =>
                bindGroups.Length > 0 && bindStride > 0 &&
                bindBones.Length == bindGroupSlotCount * bindStride &&
                bindWeights.Length == bindStride * bindGroupSlotCount;

            public Mesh(BinaryReader br, byte version) {
                triangleCount = br.ReadUInt32();
                vertsCount = br.ReadUInt32();
                // PMG 0x12 (Scania TDS 2012, and newer SCS titles) inserts two ints here. Observed
                // values are 0xFFFFFFF0 and 1 for every mesh of every 0x12 file probed; their meaning
                // is not decoded yet (candidates: uv/bone masks). Decoding them is not needed for
                // geometry or material lookup.
                if (version >= 0x12) {
                    unknownInt0 = br.ReadInt32();
                    unknownInt1 = br.ReadInt32();
                }
                unint0 = br.ReadInt32();
                material = br.ReadInt32();

                boundInfo = new BoundInfo(br);

                vertPositionOffset = br.ReadInt32();
                vertNormalOffset = br.ReadInt32();
                vertUVOffset = br.ReadInt32();
                vertColorOffset = br.ReadInt32();
                vertColor2Offset = br.ReadInt32();
                vertTangentOffset = br.ReadInt32();
                triangleOffset = br.ReadInt32();
                bindOffset = br.ReadInt32();
                bindBonesOffset = br.ReadInt32();
                bindBonesWeightOffset = br.ReadInt32();

            }

            public void LoadVertix(BinaryReader br) {
                //读顶点/法线
                vertex = new Vec3[vertsCount];
                br.BaseStream.Seek(vertPositionOffset, SeekOrigin.Begin);
                for(int i = 0; i < vertsCount; i++) {
                    vertex[i] = Util.ReadVector3(br);
                }
                normal = new Vec3[vertsCount];
                br.BaseStream.Seek(vertNormalOffset, SeekOrigin.Begin);
                for(int i = 0; i < vertsCount; i++) {
                    normal[i] = Util.ReadVector3(br);
                }

                uv = new Vec2[vertsCount];
                br.BaseStream.Seek(vertUVOffset, SeekOrigin.Begin);
                for(int i = 0; i < vertsCount; i++) {
                    uv[i] = Util.ReadVector2(br);
                }
                color = new uint[vertsCount];
                br.BaseStream.Seek(vertColorOffset, SeekOrigin.Begin);
                for(int i = 0; i < vertsCount; i++) {
                    color[i] = br.ReadUInt32();
                }

                br.BaseStream.Seek(triangleOffset, SeekOrigin.Begin);
                triangle = new ushort[triangleCount];
                for(int i = 0; i < triangleCount; i++) {
                    triangle[i] = br.ReadUInt16();
                }
            }

            /// <summary>
            /// Reads and decodes the vertex→bone bind table of this mesh (see <see cref="bindBones"/> and
            /// <see cref="bindWeights"/>).
            /// Every offset in the record is an <b>absolute file offset</b> (verified: the mesh records
            /// sit at 0x2E4…, their vertex arrays at 0x770…, and <c>bindOffset</c> always equals
            /// <c>animBindsOffset</c>). All offsets and lengths are validated, so a short or absent region
            /// yields empty arrays instead of an exception — the mesh then renders unskinned in model
            /// space.
            /// </summary>
            /// <param name="bindWeightsEnd">
            /// End of the mesh's weight region (the next mesh's bind offset, or
            /// <c>animBindsOffset + animBindsSize</c> for the last mesh). The table itself occupies
            /// <c>slotCount * bindStride</c> bytes; the remainder (0 or 2 bytes on every shipped mesh) is
            /// the zero padding that aligns the next region to 4 bytes.
            /// </param>
            public void LoadBind(BinaryReader br, long bindWeightsEnd) {
                bindGroups = Array.Empty<ushort>();
                bindBones = Array.Empty<byte>();
                bindWeights = Array.Empty<byte>();
                bindStride = 0;
                bindGroupSlotCount = 0;
                bindPadding = 0;

                long length = br.BaseStream.Length;
                int verts = (int)vertsCount;
                if (verts <= 0) {
                    return;
                }

                if (bindOffset < 0) {
                    // No bind region at all — the case for the ~1809 static meshes.
                    return;
                }

                if (bindBonesOffset < bindOffset ||
                    bindBonesWeightOffset < bindBonesOffset || bindWeightsEnd < bindBonesWeightOffset ||
                    bindWeightsEnd > length || bindOffset + (long)verts * 2 > length) {
                    BindTableReject = "region offsets out of range";
                    return;
                }

                if (unint0 <= 0 || unint0 > 255) {
                    BindTableReject = $"unint0={unint0} is not a usable bone-slot stride";
                    return;
                }

                br.BaseStream.Seek(bindOffset, SeekOrigin.Begin);
                var groups = new ushort[verts];
                int slotCount = 0;
                for(int i = 0; i < verts; i++) {
                    groups[i] = br.ReadUInt16();
                    if (groups[i] + 1 > slotCount) {
                        slotCount = groups[i] + 1;
                    }
                }

                long boneBytes = bindBonesWeightOffset - bindBonesOffset;
                long weightBytes = bindWeightsEnd - bindBonesWeightOffset;
                long expected = (long)slotCount * unint0;
                if (slotCount <= 0 || boneBytes != expected || weightBytes < expected ||
                    weightBytes - expected > 3) {
                    BindTableReject =
                        $"slotCount={slotCount} stride={unint0} needs {expected} bytes but the regions hold " +
                        $"{boneBytes} (bones) and {weightBytes} (weights)";
                    return;
                }

                bindGroups = groups;
                bindStride = unint0;
                bindGroupSlotCount = slotCount;
                bindPadding = (int)(weightBytes - expected);

                bindBones = new byte[expected];
                br.BaseStream.Seek(bindBonesOffset, SeekOrigin.Begin);
                for(int i = 0; i < expected; i++) {
                    bindBones[i] = br.ReadByte();
                }

                bindWeights = new byte[expected];
                br.BaseStream.Seek(bindBonesWeightOffset, SeekOrigin.Begin);
                for(int i = 0; i < expected; i++) {
                    bindWeights[i] = br.ReadByte();
                }
            }

            /// <summary>Why the bind table was rejected (empty when it decoded). Diagnostics only.</summary>
            public string BindTableReject { get; private set; } = "";

            /// <summary>Bone index of one slot of a bind group, or -1 for an unused (0xFF) slot.</summary>
            public int BindBone(int group, int slot) {
                if (group < 0 || group >= bindGroupSlotCount || slot < 0 || slot >= bindStride) {
                    return -1;
                }
                byte b = bindBones[group * bindStride + slot];
                return b == 0xFF ? -1 : b;
            }

            /// <summary>Influence of one slot of a bind group in 0…1 (0 for an unused slot).</summary>
            public float BindWeight(int group, int slot) {
                if (group < 0 || group >= bindGroupSlotCount || slot < 0 || slot >= bindStride) {
                    return 0f;
                }
                return bindWeights[group * bindStride + slot] / 255f;
            }

            /// <summary>
            /// Dominant influence of a bind group: the bone with the largest weight (lowest index on a
            /// tie). Returns -1 when the group lists no bone at all (an unskinned group).
            /// </summary>
            public int DominantBone(int group, out float weight, out float secondary) {
                weight = 0f;
                secondary = 0f;
                int best = -1;
                for (int s = 0; s < bindStride; s++) {
                    int bone = BindBone(group, s);
                    if (bone < 0) {
                        continue;
                    }
                    float w = BindWeight(group, s);
                    if (w > weight) {
                        secondary = weight;
                        weight = w;
                        best = bone;
                    } else if (w > secondary) {
                        secondary = w;
                    }
                }
                return best;
            }
        }

        public class BoundInfo {
            public Vec3 center;
            public float diagonalSize; //对角线尺寸
            public Vec3 coord1;
            public Vec3 coord2;

            public BoundInfo(BinaryReader br) {
                center = Util.ReadVector3(br);
                diagonalSize = br.ReadSingle();
                coord1 = Util.ReadVector3(br);
                coord2 = Util.ReadVector3(br);
            }
        }

    }

    /*
    struct pmg {
        struct pmg_header_t     header;
        u8                      padding[header.m_bone_offset - 116 /* sizeof(pmg_header_t) /];
        struct pmg_bone_t       bones[header.m_bone_count];
        struct pmg_part_t       parts[header.m_part_count];
        struct pmg_locator_t    locators[header.m_locator_count];
        struct pmg_piece_t      pieces[header.m_piece_count];
    };
    */
}

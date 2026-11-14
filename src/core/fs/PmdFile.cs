using BusDriver.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace BusDriver.Core.fs {
    public class PmdFile {
        public uint version;

        public uint materialCount;
        public uint lookCount;
        public uint meshCount;  //(matches amount of meshes in PMG)
        public uint variantCount;
        public uint groupCount; //(matches amount of groups in PMG)
        public uint attribCount;//(matches amount of groups in PMG)

        public uint attribValueSize;   //m_dwSizeMatMap
        public uint materialPathLength;//m_dwSizeMatText

        public uint lookOffset;
        public uint variantOffset;
        public uint partAttribOffset;
        public uint attribValueOffset;
        public uint attribOffset;
        public uint matrialOffset;
        public uint matrialPathOffset;
        //↑size=64

        public Token[] looks;
        public Token[] variants;

        public AttribLink[] attribLinks;
        public AttribDef[] attribDefs;

        public byte[] attribValuses;

        public uint[] matrialOffsets;
        public byte[] materialPaths;
        public string[] matPath;

        public PmgFile pmgFile;

        public PmdFile(string path) {
            Read(FsIO.OpenBinaryReader(path));
            string pmgPath = path.Replace(".pmd", ".pmg");
            pmgFile = new PmgFile(pmgPath);
        }

        public void Read(BinaryReader br) {
            version = br.ReadUInt32();

            materialCount = br.ReadUInt32();
            lookCount = br.ReadUInt32();
            meshCount = br.ReadUInt32();
            variantCount = br.ReadUInt32();
            groupCount = br.ReadUInt32();
            attribCount = br.ReadUInt32();

            attribValueSize = br.ReadUInt32();
            materialPathLength = br.ReadUInt32();

            lookOffset = br.ReadUInt32();
            variantOffset = br.ReadUInt32();
            partAttribOffset = br.ReadUInt32();
            attribValueOffset = br.ReadUInt32();
            attribOffset = br.ReadUInt32();
            matrialOffset = br.ReadUInt32();
            matrialPathOffset = br.ReadUInt32();

            looks = new Token[lookCount];
            for (uint i = 0; i < lookCount; i++) {
                looks[i]=new Token(br);
            }
            variants = new Token[variantCount];
            for (uint i = 0; i < variantCount; i++) {
                variants[i]=new Token(br);
            }

            attribLinks = new AttribLink[groupCount];
            for (uint i = 0; i < groupCount; i++) {
                attribLinks[i] = new AttribLink(br);
            }
            attribDefs = new AttribDef[attribCount];
            for (uint i = 0; i < attribCount; i++) {
                attribDefs[i]=new AttribDef(br);
            }

            attribValuses = new byte[variantCount * attribValueSize];
            for (uint i = 0; i < variantCount * attribValueSize; i++) {
                attribValuses[i] = br.ReadByte();
            }

            matrialOffsets = new uint[lookCount*materialCount];
            for (uint i = 0; i < lookCount * materialCount; i++) {
                matrialOffsets[i] = br.ReadUInt32();
            }

            materialPaths = new byte[materialPathLength];
            for(uint i = 0; i < materialPathLength; i++) {
                materialPaths[i] = br.ReadByte();
            }
            // Paths are NUL-separated; the block is padded, so drop empty tail entries.
            matPath = Encoding.ASCII.GetString(materialPaths, 0, materialPaths.Length)
                .Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
            br.Close();
        }

        /// <summary>
        /// Material path for a (look, material) pair. The offset table is laid out
        /// look-major: index = look * materialCount + material (not look * lookCount + material).
        /// </summary>
        public string GetMatPath(int look, int mat) {
            if (matPath == null || matPath.Length == 0) {
                return null;
            }
            int index = look * (int)materialCount + mat;
            if (index < 0 || index >= matPath.Length) {
                return null;
            }
            return matPath[index];
        }

        /// <summary>
        /// Finds the material-look index whose token name matches <paramref name="name"/>
        /// (case-insensitive), for example the bus-stop looks <c>active</c> / <c>inactive</c>.
        /// Returns -1 when no look carries that name.
        /// </summary>
        public int GetLookIndex(string name) {
            if (looks == null || string.IsNullOrEmpty(name)) {
                return -1;
            }

            for (int i = 0; i < looks.Length; i++) {
                if (string.Equals(looks[i].Text, name, StringComparison.OrdinalIgnoreCase)) {
                    return i;
                }
            }

            return -1;
        }

        /// <summary>
        /// Finds the variant whose token name matches <paramref name="name"/> (case-insensitive), for
        /// example the Scania truck <c>a_cabin</c> / <c>chs_4x2</c> variants. Returns -1 when no variant
        /// carries that name.
        /// </summary>
        public int GetVariantIndex(string name) {
            if (variants == null || string.IsNullOrEmpty(name)) {
                return -1;
            }

            for (int i = 0; i < variants.Length; i++) {
                if (string.Equals(variants[i].Text, name, StringComparison.OrdinalIgnoreCase)) {
                    return i;
                }
            }

            return -1;
        }

        /// <summary>
        /// Whether the PMG group at <paramref name="groupIndex"/> is visible in
        /// <paramref name="variantIndex"/>. The variant masks are <c>variantCount × attribValueSize</c>
        /// bytes of little-endian int32; <c>attribDefs[groupIndex].offset</c> is where group
        /// <c>groupIndex</c> stores its bit (all groups use the <c>visible</c> attribute on Scania data),
        /// and every nonzero value means "visible".
        /// </summary>
        public bool IsGroupVisible(int variantIndex, int groupIndex) {
            if (variantIndex < 0 || groupIndex < 0 || attribValuses == null || attribDefs == null) {
                return true;
            }
            if (variantIndex >= variantCount || groupIndex >= attribDefs.Length) {
                return true;
            }

            long offset = (long)variantIndex * attribValueSize + attribDefs[groupIndex].offset;
            if (offset < 0 || offset + sizeof(int) > attribValuses.Length) {
                return true;
            }

            return BitConverter.ToInt32(attribValuses, (int)offset) != 0;
        }

        /// <summary>
        /// Whether the group is visible in at least one of the selected variants. An empty selection
        /// means "no variant filtering" and every group stays visible (the historical behaviour).
        /// </summary>
        public bool IsGroupVisible(IReadOnlyList<int> variantIndices, int groupIndex) {
            if (variantIndices == null || variantIndices.Count == 0) {
                return true;
            }

            for (int i = 0; i < variantIndices.Count; i++) {
                if (IsGroupVisible(variantIndices[i], groupIndex)) {
                    return true;
                }
            }

            return false;
        }

        public class AttribLink {
            public int from;
            public int to;
            public AttribLink(BinaryReader br) {
                from = br.ReadInt32();
                to = br.ReadInt32();
            }
        }

        public class AttribDef {
            public Token name;
            public int type;   //0 = INT
            public int offset; //offset in value block
            public AttribDef(BinaryReader br) {
                name = new Token(br);
                type = br.ReadInt32();
                offset = br.ReadInt32();
            }
        }
    }
}

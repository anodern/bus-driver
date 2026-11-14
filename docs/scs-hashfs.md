# SCS HashFS v1 archives (`.scs`)

**Status: implemented** in `src/core/vfs/HashFsV1Archive.cs`; verified byte-exactly against the
official `scs_extractor` output from Scania Truck Driving Simulator (19,166 files / 1,010,909,426 B).

SCS shipped two unrelated `.scs` container families over the years. `ScsArchiveFs` sniffs the first
four bytes and dispatches:

| First bytes | Container | Reader |
|---|---|---|
| `P` `K` | ZIP (Bus Driver 2007 `base.scs`, pre-HashFS mods) | `ScsZipArchiveFs` (`System.IO.Compression`) |
| `S` `C` `S` `#` + version 1 + `CITY` | HashFS v1 (Scania TDS, pre-1.50 ETS2) | `HashFsV1Archive` |
| `S` `C` `S` `#` + version 2 | HashFS v2 (ETS2 1.50+, GDeflate) | **not supported** — extract with `scs_extractor` |

## Legacy ZIP `.scs` (Bus Driver 2007)

The original Bus Driver ships its `base.scs` as a plain ZIP, so no HashFS parsing is involved:
11,446 entries → 10,897 files + 549 directories, 303,904,943 B uncompressed, store 5,078 / deflate
6,368 entries, standard CRC-32, no ZIP64 and no archive comment. `ScsZipArchiveFs` reads it as
shipped — verified by a full extraction round-trip (10,897/10,897 files byte-identical, 0 read
errors) and by mounting the real install.

That install also ships a **partial** extracted `base/` tree (7,142 files); the archive carries
4,309 files it lacks (3,076 under `effect/`, 708 under `vehicle/`, 304 under `font/`, …).
`GameDataMount` mounts both layers of a location — `base/` above, `base.scs` below — so the
incomplete tree no longer hides the archive. See [vfs.md](vfs.md#mount-order).

## `.scs` mods

`mods/` accepts both container families (plus `.zip` and loose folders) and layers them above the base
data; see [vfs.md#mods](vfs.md#mods). Era mods are handled as shipped:

- **HashFS v1 `.scs` mods** (18 Wheels of Steel, Euro Truck Simulator 1, pre-1.50 ETS2): the name walk is
  seeded with the known top-level roots and the archive stem, so mod archives whose root listing is
  missing or empty (`core.scs`-style unlinked subtrees) still resolve. Entries with `crc = 0` skip the
  CRC check — some third-party packers left the field empty — while size checks and the CRC of official
  archives stay enforced.
- **ZIP `.scs`/`.zip` mods**: read through `ScsZipArchiveFs`.
- **Wrapper folders**: archives packed as `mymod/def/...` are mounted with the wrapper stripped (only
  when every entry shares that one top folder and it contains a known data root); root-aligned archives
  are mounted unchanged.
- **Subtree/fragment mods** that only carry a `def/`, `model/`, … fragment are mounted as-is by the
  same known-root seeding, so files resolve at their normal game-relative paths.

## Layout (HashFS v1)

All integers little-endian; offsets are absolute file positions.

```
header (20 bytes)
  char[4]  magic       "SCS#"
  u16      version     1
  u16      salt        0 in all SCS-shipped archives
  char[4]  hashMethod  "CITY" (CityHash64)
  u32      entryCount
  u32      entryTableOffset   (0x1000 in all SCS-shipped archives)

entry table: entryCount × 32 bytes
  u64  hash        CityHash64(path) — the lookup key
  u64  offset      payload position
  u32  flags       bit0 = directory, bit1 = zlib-compressed; bit2 is set on every Scania entry
                   (dirs: 5 raw / 7 compressed, files: 4 raw / 6 compressed)
  u32  crc32       zlib CRC-32 of the *uncompressed* payload (0 for empty payloads)
  u32  size        uncompressed size
  u32  zsize       stored size

payload at offset, zsize bytes
  raw, or one zlib/RFC-1950 stream inflating to exactly <size> bytes
```

Directory payloads are UTF-8 text: one name per line, a leading `*` marks a subdirectory
(root listing starts `*def`, `*material`, `*model`, …). File names are **not** stored in the table —
they are recovered by walking these listings and hashing each listed name. `.tobj`, `.dds`, etc. are
ordinary separate entries in v1.

### Path hashing

`hash = CityHash64(utf8(path))` with forward slashes, no leading slash; the archive root is `""`.
The archive uses the **2011 CityHash** implementation shipped in `String::CityHash` 0.10 (Google
`city.cc`, copyright 2011). Modern CityHash releases changed the algorithm and will not match.
`src/core/fs/CityHash64.cs` is a port of that variant (`K0 = 0xc3a5c85c97cb3127`,
`K1 = 0xb492b66fbe98f273`, `K2 = 0x9ae16a3b2f90404f`, `K3 = 0xc949d7c7509e6557`,
`kMul = 0x9ddfea08eb382d69`) and is pinned by test vectors in `HashFsTests.cs`.

### Subtrees and roots

Some archives are subtrees whose top-level node is not `""` (e.g. `locale.scs` starts at `locale`;
the official extractor refuses them with `*** ERROR *** : Root directory not found`). The reader
seeds its directory walk with `""`, the known SCS top-level names (`def`, `material`, `model`,
`vehicle`, `map`, `ui`, `sound`, `automat`, `locale`, `base`, `system`, `unit`, `video`, `effect`,
`font`, `matlib`, `prefab`, `uilab`), the archive stem and the stem before `_`. Unknown listings are
still reachable through `TryGetEntry(hash)` / `ReadEntry(hash)`.

## Implementation

| File | Contents |
|---|---|
| `src/core/vfs/ScsArchiveFs.cs` | container sniffing + dispatch, `Container` = `zip` / `hashfs1` |
| `src/core/vfs/HashFsV1Archive.cs` | header/table parse, lazy name-table walk, `OpenRead`, CRC/size verification, diagnostics; `SafeFileHandle` + `RandomAccess.Read` so concurrent reads are safe |
| `src/core/vfs/ScsZipArchiveFs.cs` | the legacy ZIP path |
| `src/core/fs/CityHash64.cs` | CityHash64 (2011 variant) |
| `src/core/fs/Crc32.cs` | zlib CRC-32 |
| `src/core/fs/ThreeNk.cs` | `3nK`-obfuscated text payload decoder (see below) |
| `tools/BusDriver.Smoke/ScsArchiveCommands.cs` | `--scs-info/list/cat/extract/verify` |
| `tools/BusDriver.Smoke/HashFsTests.cs` | vectors, synthetic archive round-trip, dispatch/corruption tests, optional real-archive pass |

Mounting works through the normal VFS: `BUS_DRIVER_BASE=<path>\base.scs` or a `mods/*.scs` HashFS
archive is picked up by `GameDataMount` without extraction. When the archive sits next to a `def.scs`
(Scania TDS and other SCS titles), that definition archive is mounted too — see
[`scs-scania-formats.md`](scs-scania-formats.md) for the truck asset chain built on top.

### CLI

```powershell
dotnet run --project tools/BusDriver.Smoke -- --scs-info   <archive.scs>
dotnet run --project tools/BusDriver.Smoke -- --scs-list   <archive.scs> [prefix] [pattern]
dotnet run --project tools/BusDriver.Smoke -- --scs-cat    <archive.scs> <game/path> [outFile]
dotnet run --project tools/BusDriver.Smoke -- --scs-cat    <archive.scs> #<entry-hash>
dotnet run --project tools/BusDriver.Smoke -- --scs-extract <archive.scs> <outputDir>
dotnet run --project tools/BusDriver.Smoke -- --scs-verify <archive.scs> [extractedDir]
dotnet run --project tools/BusDriver.Smoke -- --scs-tests   # unit tests (no game data needed)
```

`--scs-tests` also accepts `BUS_DRIVER_SCS_ARCHIVE=<base.scs>` to run the CRC pass over a real
archive. `--scs-verify <archive> <extractedDir>` compares every archive file against the reference
tree produced by the official `scs_extractor` (file set, size and bytes).

## Verification (Scania Truck Driving Simulator)

| Archive | Entries | Files recovered | Bytes | Reference comparison |
|---|---|---|---|---|
| `def.scs` | 775 | 690 (85 dirs) | 11,970,219 | 690/690 identical to `scs_extractor` output |
| `media.scs` | 541 | 526 (15 dirs) | 1,495,542,894 | 526/526 identical |
| `base.scs` | 19,852 | 19,166 (686 dirs) | 1,010,909,426 | 19,166/19,166 identical, 0 read errors |
| `locale.scs` | 104 | 69 (34 dirs) | 2,285,636 | extractor cannot open (subtree root); walk yields all 34 language dirs |

`base.scs` names stored without any plaintext path index resolve only through the walk, so the
byte-exact match against the official extractor tree is the authoritative proof of the hash and
listing logic.

## Known limitations

- **HashFS v2** (ETS2 ≥ 1.50 / ATS): GDeflate tiles and a different table — must use
  `scs_extractor` for now. Opening one throws `NotSupportedException` with that instruction.
- **Orphan entries**: repacked archives may contain a table entry no listing references
  (`locale.scs` has one 992 B high-entropy payload whose path cannot be reconstructed);
  `UnresolvedEntryCount` reports them as diagnostics, they are not silently dropped.
- **Single-file archives without a directory tree** (`base_cfg.scs`: one raw 105 B entry, a
  `3nK`-encoded config blob) cannot be reached by name — read it by hash. The official extractor
  fails on these too ("Root directory not found").
- Zero-length payloads (`size == 0 && zsize == 0`) are short-circuited, not inflated — archives
  contain empty files and empty directories with flags `4`/`2` and `7`/`5`.

## `3nK`-obfuscated payloads

Some SCS text payloads are stored XOR-obfuscated: 4-byte magic `'3' 'n' 'K' 0x01`, one unknown
byte, a seed byte, then the payload XORed with a fixed 256-byte key advanced by the seed:
`out[j] = in[j] ^ KEY[(seed + j) & 0xFF]`. `ThreeNk.Decode` implements it; `--scs-cat` detects the
magic and decodes before printing. Scania `base_cfg.scs` holds exactly one such entry:

```powershell
dotnet run --project tools/BusDriver.Smoke -- --scs-cat `
  "I:\SteamLibrary\steamapps\common\Scania Truck Driving Simulator\base_cfg.scs" "#fb3a3294f8ac99c"
```

```text
SiiNunit
{
valid_langs : .enabled.languages {

	project_name: "SCANIA Truck Driving Simulator"
}
}
```

No file in `base.scs` itself starts with the `3nK` magic (`base_cfg.scs` is the only obfuscated
container in this game), so normal SII/def parsing needs no extra step.

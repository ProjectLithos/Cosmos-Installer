#!/usr/bin/env python3
"""Read-only external validator for the exact prototype disk layout."""
import argparse
import struct
import uuid
import zlib
from pathlib import Path
import re

SECTOR = 512
BLOCKS = 1048576
FIRST = 2048
LAST = BLOCKS - 34
ESP = uuid.UUID("c12a7328-f81f-11d2-ba4b-00a0c93ec93b")
DATA = uuid.UUID("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7")

def require(condition, message):
    """Reject a failed validation condition with its descriptive error message."""
    if not condition:
        raise ValueError(message)

def verify(path, require_settings=False, require_completion=False, expected_layout="any", require_regional_settings=False):
    """Read and validate the prototype disk image without modifying it."""
    with path.open("rb") as f:
        size = path.stat().st_size
        require(512 * 1024 * 1024 <= size <= 2048 * 1024 * 1024 and size % (1024 * 1024) == 0,
                "unexpected disk size")
        blocks = size // SECTOR
        last = blocks - 34
        def read(lba, count=1):
            """Read a bounded range of complete logical disk sectors."""
            require(lba >= 0 and count >= 0 and lba + count <= blocks, "invalid sector range")
            f.seek(lba * SECTOR)
            data = f.read(count * SECTOR)
            require(len(data) == count * SECTOR, "short disk read")
            return data
        mbr = read(0)
        require(mbr[510:] == b"\x55\xaa" and mbr[450] == 0xee, "protective MBR missing")
        require(struct.unpack_from("<II", mbr, 454) == (1, blocks - 1), "wrong MBR coverage")
        def header(lba, alternate, entries_lba):
            """Validate a GPT header and its entry-array CRC, returning the disk ID and entries."""
            h = read(lba)
            sig, revision, size, crc, reserved, own, other, first, last_usable, disk_id, table, count, width, table_crc = struct.unpack_from("<8sIIIIQQQQ16sQIII", h)
            require((sig, revision, size, reserved) == (b"EFI PART", 0x10000, 92, 0), "invalid GPT header")
            check = bytearray(h[:size])
            check[16:20] = bytes(4)
            require(zlib.crc32(check) == crc, "GPT header CRC mismatch")
            require((own, other, first, last_usable, table, count, width) == (lba, alternate, 34, last, entries_lba, 128, 128), "invalid GPT geometry")
            entries = read(table, 32)
            require(zlib.crc32(entries) == table_crc, "entry array CRC mismatch")
            return disk_id, entries
        primary_id, primary_table = header(1, blocks - 1, 2)
        backup_id, backup_table = header(blocks - 1, 1, blocks - 33)
        require(primary_id == backup_id != bytes(16) and primary_table == backup_table, "GPT copies disagree")
        if require_completion:
            token = uuid.UUID(bytes_le=primary_id).hex.encode("ascii")
            require(read(128) == (b"COSMOS-INSTALL-V1:" + token).ljust(SECTOR, b"\x00"),
                    "original authorization marker mismatch")
            require(read(129) == (b"COSMOS-INSTALL-COMPLETE-V1:" + token).ljust(SECTOR, b"\x00"),
                    "missing or invalid completion receipt")
            print("PASS: token-bound completion receipt.")

        require(uuid.UUID(bytes_le=primary_table[:16]) == ESP, "wrong ESP type")
        require(primary_table[16:32] not in (bytes(16), primary_id), "invalid partition GUID")
        esp_first, esp_last = struct.unpack_from("<QQ", primary_table, 32)
        require(esp_first == FIRST and FIRST <= esp_last <= last, "wrong ESP bounds")
        if any(primary_table[128:256]):
            require(uuid.UUID(bytes_le=primary_table[128:144]) == DATA, "wrong data partition type")
            require(primary_table[144:160] not in (bytes(16), primary_id, primary_table[16:32]), "invalid data partition GUID")
            data_first, data_last = struct.unpack_from("<QQ", primary_table, 160)
            require(data_first == esp_last + 1 and data_first % 2048 == 0 and data_last == last and
                    esp_last - FIRST + 1 >= 384 * 2048 and data_last - data_first + 1 >= 384 * 2048,
                    "invalid data partition bounds")
            require(not any(primary_table[256:]), "unexpected extra partitions")
        else:
            require(esp_last == last and not any(primary_table[128:]), "wrong whole-disk partition bounds")
            data_first = None

        actual_layout = "split" if data_first is not None else "single"
        require(expected_layout in ("any", actual_layout), "unexpected partition layout: " + actual_layout)

        def fat_geometry(first, end):
            """Validate FAT32 geometry within the exact partition bounds."""
            bpb = read(first)
            require(bpb[510:] == b"\x55\xaa" and struct.unpack_from("<H", bpb, 11)[0] == 512, "invalid FAT boot sector")
            spc, reserved, fats = struct.unpack_from("<BHB", bpb, 13)
            require(spc and not spc & (spc - 1) and reserved > 0 and fats in (1, 2), "invalid FAT geometry")
            roots, total16, _, fat16 = struct.unpack_from("<HHBH", bpb, 17)
            total = struct.unpack_from("<I", bpb, 32)[0]
            fat_size = struct.unpack_from("<I", bpb, 36)[0]
            root = struct.unpack_from("<I", bpb, 44)[0]
            require(not roots and not total16 and not fat16 and fat_size > 0 and root >= 2, "not FAT32")
            require(total <= end - first + 1 and total > reserved + fats * fat_size, "FAT size does not match partition")
            clusters = (total - reserved - fats * fat_size) // spc
            require(clusters >= 65525 and root <= clusters + 1, "not a valid FAT32 cluster count")
            require((clusters + 2) * 4 <= fat_size * 512 <= 32 * 1024 * 1024, "invalid FAT length")
            fat = read(first + reserved, fat_size)
            return spc, root, clusters, fat, first + reserved + fats * fat_size

        if data_first is not None:
            _, data_root, _, data_fat, _ = fat_geometry(data_first, last)
            require(struct.unpack_from("<I", data_fat, data_root * 4)[0] & 0x0fffffff >= 0x0ffffff8,
                    "invalid empty data root cluster chain")
        spc, root, clusters, fat, data_start = fat_geometry(FIRST, esp_last)
        def chain(start):
            """Yield FAT32 cluster contents while rejecting invalid or cyclic chains."""
            seen = set()
            while 2 <= start <= clusters + 1:
                require(start not in seen, "cyclic FAT chain")
                seen.add(start)
                yield read(data_start + (start - 2) * spc, spc)
                start = struct.unpack_from("<I",fat,start*4)[0] & 0x0fffffff
                if start >= 0x0ffffff8:
                    return
            raise ValueError("invalid FAT cluster chain")
        def directory(cluster):
            """Yield names, cluster addresses, lengths and types from a FAT32 directory."""
            long_parts = {}
            for block in chain(cluster):
                for offset in range(0,len(block),32):
                    e = block[offset:offset+32]
                    if e[0] == 0:
                        return
                    if e[0] == 0xe5:
                        long_parts = {}
                        continue
                    if e[11] == 0x0f:
                        if e[0] & 0x40:
                            long_parts = {}
                        long_parts[e[0] & 0x1f] = e[1:11] + e[14:26] + e[28:32]
                        continue
                    if e[11] & 8:
                        long_parts = {}
                        continue
                    if long_parts:
                        name = b"".join(long_parts[i] for i in sorted(long_parts)).decode("utf-16le").split("\x00")[0].rstrip("\uffff")
                    else:
                        name = e[:8].decode("ascii").rstrip() + ("." + e[8:11].decode("ascii").rstrip() if e[8:11].strip() else "")
                    long_parts = {}
                    high = struct.unpack_from("<H",e,20)[0]
                    low, size = struct.unpack_from("<HI",e,26)
                    yield name.lower(), (high<<16)|low, size, bool(e[11]&16)
        def find(path):
            """Resolve a case-insensitive FAT path and return its starting cluster and size."""
            cluster = root
            parts = path.lower().split("/")
            for i, part in enumerate(parts):
                matches = [e for e in directory(cluster) if e[0] == part]
                require(len(matches) == 1, "missing or ambiguous FAT path: " + path)
                _, cluster, size, isdir = matches[0]
                require(isdir == (i != len(parts)-1), "wrong FAT path type: " + path)
            require(size > 0, "empty boot file")
            return cluster, size
        def prefix(path, n):
            """Read the requested initial bytes from a boot file and return its recorded length."""
            cluster, size = find(path)
            require(size >= n, "short boot file: " + path)
            return next(chain(cluster))[:n], size
        elf, _ = prefix("boot/kernel.elf",64)
        require(elf[:6] == b"\x7fELF\x02\x01" and struct.unpack_from("<H",elf,18)[0] == 62, "invalid x64 ELF")
        pe, _ = prefix("EFI/BOOT/BOOTX64.EFI",64)
        require(pe[:2] == b"MZ", "invalid EFI binary")
        config, size = prefix("limine.conf",1)
        c, size = find("limine.conf")
        require(size <= 4096, "unexpected configuration size")
        config = b"".join(chain(c))[:size]
        require(b"path: boot():/boot/kernel.elf" in config and b"protocol: limine" in config, "incorrect boot configuration")
        matches = [entry for entry in directory(root) if entry[0] == "cosmos.cfg"]
        require(len(matches) <= 1, "ambiguous settings file")
        if matches:
            _, start, size, is_directory = matches[0]
            require(not is_directory and 0 < size <= 128, "invalid settings file size")
            settings = b"".join(chain(start))[:size].decode("ascii").split("\n")
            legacy = len(settings) == 4 and settings[0] == "COSMOS-SETUP-V1" and settings[-1] == ""
            current = len(settings) == 6 and settings[0] == "COSMOS-SETUP-V2" and settings[-1] == ""
            require((legacy or current) and
                    settings[1] in ("us", "gb", "de", "fr", "es", "tr", "dvorak") and
                    re.fullmatch(r"[A-Za-z0-9](?:[A-Za-z0-9-]{0,22}[A-Za-z0-9])?", settings[2]),
                    "invalid installer settings")
            if current:
                require(settings[3] in ("en-US", "en-GB", "de-DE", "fr-FR", "es-ES", "tr-TR") and
                        settings[4] in ("UTC", "Europe/London", "Europe/Berlin", "Europe/Paris", "Europe/Madrid",
                                        "Europe/Istanbul", "America/New_York", "America/Chicago", "America/Denver",
                                        "America/Los_Angeles", "Asia/Kolkata", "Asia/Shanghai", "Asia/Manila",
                                        "Asia/Tokyo", "Australia/Sydney"), "invalid regional preferences")
                print("PASS: saved regional preferences:", settings[3], settings[4])
            require(not require_regional_settings or current, "missing V2 regional preferences")
            print("PASS: installed settings:", settings[1], settings[2])
        else:
            require(not (require_settings or require_regional_settings), "missing installer settings")
        if data_first is not None:
            print("PASS: separate FAT32 data partition geometry.")
        print("PASS: protective MBR, both GPT headers and CRCs, mirrored partition arrays, FAT32 ESP and boot-file structure.")
        print("Note: this validates disk structure, not executable authenticity or actual firmware boot.")

if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("image", type=Path)
    parser.add_argument("--require-settings", action="store_true", help="Require the installed settings file (V1 or V2).")
    parser.add_argument("--require-completion", action="store_true", help="Require the 0.3.1 completion receipt.")
    parser.add_argument("--require-regional-settings", action="store_true", help="Require the V2 settings record.")
    parser.add_argument("--expected-layout", choices=("any", "single", "split"), default="any", help="Require the selected partition layout.")
    args = parser.parse_args()
    try:
        verify(args.image, args.require_settings, args.require_completion, args.expected_layout, args.require_regional_settings)
    except (OSError, ValueError, struct.error, UnicodeError) as e:
        parser.exit(1, f"FAIL: {e}\n")

"""Independent synthetic image exercises the read-only disk validator."""
import contextlib
import io
import pathlib
import struct
import sys
import tempfile
import unittest
import uuid
import zlib

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / "tools"))
import verify_gpt as v

def fixture(path, blocks=v.BLOCKS, split=False, settings=False, completed=False, regional_record=None):
    """Create a sparse synthetic GPT/FAT32 image for exercising the inspector."""
    with path.open("wb") as f:
        last = blocks - 34
        f.truncate(blocks * v.SECTOR)
        def put(lba, data):
            """Write fixture bytes at the specified logical sector."""
            f.seek(lba * 512)
            f.write(data)
        disk_id = uuid.UUID("79eea0a1-71c3-4aed-a7ef-c5ac9c296213").bytes_le
        part_id = uuid.UUID("79eea0a1-71c3-4aed-a7ef-c5ac9c296214").bytes_le
        entries = bytearray(16384)
        esp_last = v.FIRST + 512 * 2048 - 1 if split else last
        struct.pack_into("<16s16sQQQ", entries, 0, v.ESP.bytes_le, part_id, v.FIRST, esp_last, 0)
        if split:
            data_id = uuid.UUID("79eea0a1-71c3-4aed-a7ef-c5ac9c296215").bytes_le
            struct.pack_into("<16s16sQQQ", entries, 128, v.DATA.bytes_le, data_id, esp_last + 1, last, 0)
        entries[56:76] = "Cosmos EFI".encode("utf-16le")
        def header(lba, other, table):
            """Encode a synthetic GPT header with an independent standard-library CRC."""
            h = bytearray(512)
            struct.pack_into("<8sIIIIQQQQ16sQIII", h, 0, b"EFI PART", 0x10000, 92, 0, 0, lba, other, 34, last, disk_id, table, 128, 128, zlib.crc32(entries))
            struct.pack_into("<I", h, 16, zlib.crc32(h[:92]))
            return h
        mbr = bytearray(512)
        mbr[450] = 0xee
        struct.pack_into("<II", mbr,454,1,blocks-1)
        mbr[510:] = b"\x55\xaa"
        put(0,mbr)
        put(1,header(1,blocks-1,2))
        put(2,entries)
        put(blocks-33,entries)
        put(blocks-1,header(blocks-1,1,blocks-33))
        if completed:
            token = uuid.UUID(bytes_le=disk_id).hex.encode("ascii")
            put(128,(b"COSMOS-INSTALL-V1:" + token).ljust(512,b"\x00"))
            put(129,(b"COSMOS-INSTALL-COMPLETE-V1:" + token).ljust(512,b"\x00"))

        # Synthetic FAT structures: enough for validator, not intended to boot.
        reserved, fats, spc, fat_size = 32, 2, 8, (blocks // 8 + 127) // 128
        bpb = bytearray(512)
        struct.pack_into("<HBHB",bpb,11,512,spc,reserved,fats)
        struct.pack_into("<III",bpb,32,esp_last-v.FIRST+1,fat_size,0)
        struct.pack_into("<I",bpb,44,2)
        bpb[510:] = b"\x55\xaa"
        put(v.FIRST,bpb)
        fat = bytearray(fat_size*512)
        for i in range(10): struct.pack_into("<I",fat,i*4,0x0fffffff)
        put(v.FIRST+reserved,fat)
        put(v.FIRST+reserved+fat_size,fat)
        data_lba = v.FIRST+reserved+fats*fat_size
        def cluster(n,data):
            """Place fixture contents in the indicated FAT32 data cluster."""
            put(data_lba+(n-2)*spc,data)
        def entry(name, number, size=0, directory=False):
            """Encode a standard short-name FAT directory entry for the fixture."""
            e = bytearray(32)
            e[:11] = name
            e[11] = 16 if directory else 32
            struct.pack_into("<HI",e,26,number,size)
            return e
        config = b"timeout: 0\n/Cosmos\n    protocol: limine\n    path: boot():/boot/kernel.elf\n"
        lfn = bytearray(32)
        lfn[0] = 0x41
        lfn[11] = 0x0f
        name = ("limine.conf\0" + "\uffff").encode("utf-16le")
        lfn[1:11], lfn[14:26], lfn[28:32] = name[:10],name[10:22],name[22:26]
        root_entries = entry(b"EFI        ",3,directory=True)+entry(b"BOOT       ",5,directory=True)+lfn+entry(b"LIMINE~1CON",8,len(config))
        if settings or regional_record is not None:
            record = regional_record if regional_record is not None else b"COSMOS-SETUP-V1\ngb\nTest-PC\n"
            root_entries += entry(b"COSMOS  CFG",9,len(record))
            cluster(9,record)
        cluster(2,root_entries)
        cluster(3,entry(b"BOOT       ",4,directory=True))
        cluster(4,entry(b"BOOTX64 EFI",7,64))
        cluster(5,entry(b"KERNEL  ELF",6,64))
        elf = bytearray(64)
        elf[:6]=b"\x7fELF\x02\x01"
        struct.pack_into("<H",elf,18,62)
        cluster(6,elf)
        cluster(7,b"MZ"+bytes(62))
        cluster(8,config)
        if split:
            data_first = esp_last + 1
            struct.pack_into("<I", bpb, 32, last - data_first + 1)
            put(data_first, bpb)
            empty_fat = bytearray(fat_size * 512)
            for i in range(3):
                struct.pack_into("<I", empty_fat, i * 4, 0x0fffffff)
            put(data_first + reserved, empty_fat)
            put(data_first + reserved + fat_size, empty_fat)

class ValidatorTests(unittest.TestCase):
    """Verify acceptance of valid structures and rejection of selected corruptions."""
    def setUp(self):
        """Create an isolated temporary image for the next test."""
        self.temp = tempfile.TemporaryDirectory()
        self.path = pathlib.Path(self.temp.name)/"test.raw"
        fixture(self.path)
    def tearDown(self):
        """Remove the temporary test image and its directory."""
        self.temp.cleanup()
    def test_valid_layout(self):
        """Accept the intact synthetic disk layout."""
        with contextlib.redirect_stdout(io.StringIO()):
            v.verify(self.path)
    def test_larger_layouts(self):
        """Accept independently constructed 513 MiB, 1 GiB and 2 GiB images."""
        for blocks in (1050624, 2097152, 4194304):
            with self.subTest(blocks=blocks), contextlib.redirect_stdout(io.StringIO()):
                fixture(self.path, blocks)
                v.verify(self.path)
    def test_split_settings(self):
        """Accept a two-partition image with a valid installed settings record."""
        fixture(self.path, 2097152, split=True, settings=True)
        with contextlib.redirect_stdout(io.StringIO()):
            v.verify(self.path, require_settings=True)
    def test_bad_data_boot(self):
        """Reject a damaged data-partition FAT boot sector."""
        fixture(self.path, 2097152, split=True, settings=True)
        with self.path.open("r+b") as f:
            f.seek((v.FIRST + 512 * 2048) * 512 + 510)
            f.write(bytes(2))
        with self.assertRaisesRegex(ValueError, "invalid FAT boot sector"):
            v.verify(self.path, require_settings=True)
    def test_missing_settings(self):
        """Refuse an older image when 0.3.0 settings verification is requested."""
        with self.assertRaisesRegex(ValueError, "missing installer settings"):
            v.verify(self.path, require_settings=True)
    def test_completion_valid(self):
        """Accept the token-bound receipt stored separately from GPT and filesystem data."""
        fixture(self.path, 2097152, split=True, settings=True, completed=True)
        with contextlib.redirect_stdout(io.StringIO()):
            v.verify(self.path, require_settings=True, require_completion=True)
    def test_completion_missing(self):
        """Reject an otherwise valid image when its completion receipt was never written."""
        fixture(self.path, 2097152, split=True, settings=True, completed=True)
        with self.path.open("r+b") as f:
            f.seek(129 * 512)
            f.write(bytes(512))
        with self.assertRaisesRegex(ValueError, "completion receipt"):
            v.verify(self.path, require_settings=True, require_completion=True)
    def test_completion_corrupt(self):
        """Reject a receipt that belongs to a different token or has been damaged."""
        fixture(self.path, 2097152, split=True, settings=True, completed=True)
        with self.path.open("r+b") as f:
            f.seek(129 * 512 + len(b"COSMOS-INSTALL-COMPLETE-V1:"))
            f.write(b"0")
        with self.assertRaisesRegex(ValueError, "completion receipt"):
            v.verify(self.path, require_settings=True, require_completion=True)
    def test_moved_backup(self):
        """Reject resizing an existing image without relocating its backup GPT."""
        with self.path.open("r+b") as f:
            f.truncate(1024 * 1024 * 1024)
        with self.assertRaisesRegex(ValueError, "geometry|coverage"):
            v.verify(self.path)
    def test_unsupported_size(self):
        """Reject a disk outside the bounded capacity range."""
        with self.path.open("r+b") as f:
            f.truncate(256 * 1024 * 1024)
        with self.assertRaisesRegex(ValueError, "unexpected disk size"):
            v.verify(self.path)
    def test_bad_header(self):
        """Reject a damaged primary GPT header checksum."""
        with self.path.open("r+b") as f:
            f.seek(512+16)
            f.write(bytes(4))
        with self.assertRaisesRegex(ValueError, "header CRC"):
            v.verify(self.path)
    def test_bad_backup_table(self):
        """Reject a damaged backup GPT entry array."""
        with self.path.open("r+b") as f:
            f.seek((v.BLOCKS-33)*512)
            f.write(b"X")
        with self.assertRaisesRegex(ValueError, "entry array CRC"):
            v.verify(self.path)
    def test_bad_bpb(self):
        """Reject a missing FAT32 boot-sector signature."""
        with self.path.open("r+b") as f:
            f.seek(v.FIRST*512+510)
            f.write(bytes(2))
        with self.assertRaisesRegex(ValueError, "FAT boot sector"):
            v.verify(self.path)

    def test_regional_settings_single(self):
        """Accept V2 regional settings on a single-partition completed image."""
        fixture(self.path, 2097152, completed=True, regional_record=b"COSMOS-SETUP-V2\ngb\nZeb\nen-GB\nEurope/London\n")
        with contextlib.redirect_stdout(io.StringIO()):
            v.verify(self.path, require_completion=True, expected_layout="single", require_regional_settings=True)

    def test_regional_settings_split(self):
        """Accept V2 regional settings on a split completed image."""
        fixture(self.path, 2097152, split=True, completed=True, regional_record=b"COSMOS-SETUP-V2\ngb\nZeb\nen-GB\nEurope/London\n")
        with contextlib.redirect_stdout(io.StringIO()):
            v.verify(self.path, require_completion=True, expected_layout="split", require_regional_settings=True)

    def test_invalid_regional_settings(self):
        """Refuse invalid language codes and time zone IDs."""
        for record in (b"COSMOS-SETUP-V2\ngb\nZeb\nxx-XX\nUTC\n",
                       b"COSMOS-SETUP-V2\ngb\nZeb\nen-GB\nMars/Olympus\n"):
            fixture(self.path, regional_record=record)
            with self.assertRaisesRegex(ValueError, "invalid regional preferences"):
                v.verify(self.path, require_regional_settings=True)

    def test_v1_rejected_if_v2_required(self):
        """Require the regional record for a newly completed 0.4 install."""
        fixture(self.path, settings=True)
        with self.assertRaisesRegex(ValueError, "missing V2 regional preferences"):
            v.verify(self.path, require_regional_settings=True)

    def test_layout_mismatch(self):
        """Refuse both directions of an unexpected test layout."""
        fixture(self.path)
        with self.assertRaisesRegex(ValueError, "unexpected partition layout"):
            v.verify(self.path, expected_layout="split")
        fixture(self.path, 2097152, split=True)
        with self.assertRaisesRegex(ValueError, "unexpected partition layout"):
            v.verify(self.path, expected_layout="single")

if __name__ == "__main__":
    unittest.main()

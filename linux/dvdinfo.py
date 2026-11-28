#!/usr/bin/env python3
"""Ask the optical drive about the inserted disc via SG_IO (no root needed for cdrom group).
Prints JSON: profile, kind, blank, totalSectors/freeSectors (DVD), mediaId."""
import ctypes, fcntl, json, os, sys

SG_IO, SG_DXFER_FROM_DEV = 0x2285, -3

class SgIoHdr(ctypes.Structure):
    _fields_ = [("interface_id", ctypes.c_int), ("dxfer_direction", ctypes.c_int), ("cmd_len", ctypes.c_ubyte),
                ("mx_sb_len", ctypes.c_ubyte), ("iovec_count", ctypes.c_ushort), ("dxfer_len", ctypes.c_uint),
                ("dxferp", ctypes.c_void_p), ("cmdp", ctypes.c_void_p), ("sbp", ctypes.c_void_p), ("timeout", ctypes.c_uint),
                ("flags", ctypes.c_uint), ("pack_id", ctypes.c_int), ("usr_ptr", ctypes.c_void_p), ("status", ctypes.c_ubyte),
                ("masked_status", ctypes.c_ubyte), ("msg_status", ctypes.c_ubyte), ("sb_len_wr", ctypes.c_ubyte),
                ("host_status", ctypes.c_ushort), ("driver_status", ctypes.c_ushort), ("resid", ctypes.c_int),
                ("duration", ctypes.c_uint), ("info", ctypes.c_uint)]

def cmd(fd, cdb, n):
    buf = ctypes.create_string_buffer(n); sense = ctypes.create_string_buffer(32); c = (ctypes.c_ubyte * len(cdb))(*cdb)
    h = SgIoHdr(interface_id=ord('S'), dxfer_direction=SG_DXFER_FROM_DEV, cmd_len=len(cdb), mx_sb_len=32, dxfer_len=n,
                dxferp=ctypes.cast(buf, ctypes.c_void_p), cmdp=ctypes.cast(c, ctypes.c_void_p),
                sbp=ctypes.cast(sense, ctypes.c_void_p), timeout=20000)
    fcntl.ioctl(fd, SG_IO, h)
    if h.status != 0 or h.host_status or h.driver_status: return None
    return buf.raw

PROFILES = {0x08: ("CD-ROM", "cd"), 0x09: ("CD-R", "cd"), 0x0A: ("CD-RW", "cd"), 0x10: ("DVD-ROM", "dvd"),
            0x11: ("DVD-R", "dvd"), 0x13: ("DVD-RW", "dvd"), 0x14: ("DVD-RW", "dvd"), 0x15: ("DVD-R DL", "dvd-dl"),
            0x16: ("DVD-R DL", "dvd-dl"), 0x1A: ("DVD+RW", "dvd"), 0x1B: ("DVD+R", "dvd"), 0x2B: ("DVD+R DL", "dvd-dl")}

def be(b, o, n): return int.from_bytes(b[o:o + n], "big")
def text(b): return "".join(ch if 32 <= ord(ch) < 127 else " " for ch in b.decode("latin-1")).strip()

def main(dev):
    out = {"present": False}
    try: fd = os.open(dev, os.O_RDONLY | os.O_NONBLOCK)
    except OSError as e: print(json.dumps({"error": str(e)})); return
    try:
        conf = cmd(fd, [0x46, 0x01, 0, 0, 0, 0, 0, 0, 8, 0], 8)
        prof = be(conf, 6, 2) if conf else 0
        if prof == 0: print(json.dumps(out)); return
        name, kind = PROFILES.get(prof, (f"profile 0x{prof:02X}", "other"))
        out.update(present=True, profile=prof, type=name, kind=kind)
        di = cmd(fd, [0x51, 0, 0, 0, 0, 0, 0, 0, 34, 0], 34)
        if di: out["blank"] = (di[2] & 3) == 0; out["erasable"] = bool(di[2] & 0x10)
        if kind.startswith("dvd"):
            ti = cmd(fd, [0x52, 1, 0, 0, 0, 1, 0, 0, 40, 0], 40)
            if ti: out["freeSectors"] = be(ti, 16, 4); out["trackSize"] = be(ti, 24, 4)
            cap = cmd(fd, [0x25, 0, 0, 0, 0, 0, 0, 0, 0, 0], 8)
            if cap: out["readCapacity"] = be(cap, 0, 4) + 1
            if prof in (0x11, 0x13, 0x14):   # DVD-R(W): pre-pit data, manufacturer ID in fields 4 and 5
                s = cmd(fd, [0xAD, 0, 0, 0, 0, 0, 0, 0x0E, 0, 64, 0, 0], 64)
                if s: out["mediaId"] = text(s[21:27] + s[29:35])
            elif prof in (0x1A, 0x1B):       # DVD+R(W): ADIP
                s = cmd(fd, [0xAD, 0, 0, 0, 0, 0, 0, 0x11, 0, 0xFF, 0, 0], 255)
                if s: out["mediaId"] = text(s[23:31]) + "/" + text(s[31:34])
            out["totalSectors"] = out.get("trackSize") or out.get("freeSectors")
    finally:
        os.close(fd)
    print(json.dumps(out))

main(sys.argv[1] if len(sys.argv) > 1 else "/dev/sr0")

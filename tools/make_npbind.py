#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""make_npbind.py - 由一份可用的 npbind.dat 生成目标游戏的 npbind.dat（修复被清空的 npbind）

用法:
  python make_npbind.py --inspect <npbind.dat>
  python make_npbind.py <模板npbind.dat> <目标NPWR> <组号label> <输出.dat>
  python make_npbind.py <模板npbind.dat> --same-npwr <输出.dat>   # 只保留第一条记录(可选改组号)

示例:
  python make_npbind.py donor_npbind.dat NPWR20023_00 0 npbind_CUSA28183_NPWR20023.dat

结构（532 字节单条记录，均为实测/文档核对）:
  0x00  128 字节文件头:
        0x00 魔数 D2 94 A0 18
        0x04 版本 00 00 00 01
        0x0C 文件总长（大端，532 = 0x214）
        0x14 记录长度（大端，384 = 0x180）
        0x1C 记录条数（大端）
  0x80  记录区，每条 384 字节，TLV:
        +0x00  00 10 00 0C  "NPWRxxxxx_yy"（12 字节 ASCII）
        +0x10  00 11 00 0C  "0" + 11 个 0（service label，ASCII 数字）
        +0x20  00 12 00 B0  176 字节不透明数据
        +0x154 00 13 00 10  16 字节不透明数据
        其余补 0
  末尾  20 字节 = SHA-1(前面全部内容)；一定要重算，否则安装后启动报 NP-34940-0
        (sceNpTrophyVshPromoteCheckRecoveryRequired2 0x805516f7)

注意:
  * NPWR 必须是该游戏奖杯集真正的编号（/user/trophy/conf/NPWRxxxxx_yy/TRPPARAM.INI、
    原版 PKG 的 npbind、TRP 的 TROPCONF、或 PSN 奖杯站都能查到）。
  * 00 12 / 00 13 两段不透明数据无法凭空生成，只能沿用模板里的字节；能用该游戏原版
    npbind 做模板时优先用原版（本脚本只改 NPWR/label 并重算 SHA-1）。
  * 合集（多奖杯集）需要多条记录，本脚本只生成单条；合集请直接用原版多记录 npbind。
"""

import hashlib
import re
import struct
import sys

HEADER_SIZE = 0x80
HASH_SIZE = 0x14
MAGIC = b"\xd2\x94\xa0\x18"
NPWR_RE = re.compile(r"^NPWR\d{5}_\d{2}$")


def be32(data, off):
    return struct.unpack_from(">I", data, off)[0]


def parse(data):
    """解析 npbind，返回 (header_len, record_size, count, records, sha_ok)。"""
    if len(data) < HEADER_SIZE + HASH_SIZE:
        raise ValueError("文件过短: %d 字节" % len(data))
    if data[:4] != MAGIC:
        raise ValueError("魔数不对: %s（期望 %s）" % (data[:4].hex(), MAGIC.hex()))
    total = be32(data, 0x0C)
    rec_size = be32(data, 0x14)
    count = be32(data, 0x1C)
    if rec_size <= 0:
        raise ValueError("记录长度非法: %d" % rec_size)
    if total != len(data):
        raise ValueError("头部总长 %d 与实际 %d 不一致" % (total, len(data)))
    if count <= 0 or HEADER_SIZE + count * rec_size + HASH_SIZE != len(data):
        raise ValueError("记录条数/长度与文件大小不符（count=%d rec=%d len=%d）"
                         % (count, rec_size, len(data)))
    sha_ok = hashlib.sha1(data[:len(data) - HASH_SIZE]).digest() == data[len(data) - HASH_SIZE:]
    records = []
    for i in range(count):
        off = HEADER_SIZE + i * rec_size
        rec = data[off:off + rec_size]
        if rec[0:4] != b"\x00\x10\x00\x0c" or rec[4:8] != b"NPWR":
            raise ValueError("第 %d 条记录没有 0010/NPWR 块: %s" % (i, rec[:16].hex()))
        if rec[0x10:0x14] != b"\x00\x11\x00\x0c":
            raise ValueError("第 %d 条记录没有 0011/label 块" % i)
        commid = rec[4:16].decode("ascii", "replace")
        raw_label = rec[0x14:0x20]
        label = raw_label.split(b"\x00", 1)[0].decode("ascii", "replace")
        records.append({"commid": commid, "label": label, "raw_label": raw_label})
    return HEADER_SIZE, rec_size, count, records, sha_ok


def inspect(path):
    data = open(path, "rb").read()
    hs, rs, count, records, sha_ok = parse(data)
    print("文件: %s" % path)
    print("长度: %d 字节（头 %d + %d×%d + SHA-1 %d）" % (len(data), hs, count, rs, HASH_SIZE))
    print("SHA-1: %s" % ("正确" if sha_ok else "不正确（安装后启动会报 NP-34940-0）"))
    for i, r in enumerate(records):
        ok = "OK" if NPWR_RE.match(r["commid"]) else "非法"
        print("  记录[%d]: %s  label=%r  (%s)" % (i, r["commid"], r["label"], ok))


def build(template, npwr, label, out):
    if not NPWR_RE.match(npwr):
        raise ValueError("NPWR 格式应为 NPWR 加 5 位数字_2 位数字，例如 NPWR20023_00；收到 %r" % npwr)
    label = str(label)
    if not label.isdigit() or not (1 <= len(label) <= 11):
        raise ValueError("label 应为 1~11 位数字（常见是 0/1/2/3）；收到 %r" % label)
    data = open(template, "rb").read()
    hs, rs, count, records, sha_ok = parse(data)
    if count != 1:
        print("提示: 模板有 %d 条记录，只取第 1 条生成单记录 npbind（%s, label=%s）"
              % (count, records[0]["commid"], records[0]["label"]), file=sys.stderr)

    header = bytearray(data[:HEADER_SIZE])
    rec = bytearray(data[HEADER_SIZE:HEADER_SIZE + rs])
    rec[4:16] = npwr.encode("ascii")
    rec[0x14:0x20] = label.encode("ascii") + b"\x00" * (12 - len(label))
    struct.pack_into(">I", header, 0x0C, HEADER_SIZE + rs + HASH_SIZE)
    struct.pack_into(">I", header, 0x1C, 1)

    body = bytes(header) + bytes(rec)
    result = body + hashlib.sha1(body).digest()
    open(out, "wb").write(result)

    # 复检
    _, _, _, new_records, new_sha_ok = parse(result)
    print("已生成: %s (%d 字节)" % (out, len(result)))
    print("  记录: %s  label=%s  模板来源=%s(label=%s)  SHA-1=%s"
          % (new_records[0]["commid"], new_records[0]["label"],
             records[0]["commid"], records[0]["label"],
             "正确" if new_sha_ok else "不正确"))


def main(argv):
    if len(argv) >= 2 and argv[0] == "--inspect":
        inspect(argv[1])
        return 0
    if len(argv) in (3, 4) and argv[1] == "--same-npwr":
        data = open(argv[0], "rb").read()
        _, _, _, records, _ = parse(data)
        label = argv[3] if len(argv) == 4 else records[0]["label"]
        build(argv[0], records[0]["commid"], label, argv[2])
        return 0
    if len(argv) == 4:
        build(argv[0], argv[1], argv[2], argv[3])
        return 0
    print(__doc__)
    return 2


if __name__ == "__main__":
    try:
        sys.exit(main(sys.argv[1:]))
    except Exception as e:
        print("错误: %s" % e, file=sys.stderr)
        sys.exit(1)

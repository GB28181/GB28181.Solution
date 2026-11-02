#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
向 SRS（GB28181 外置 SIP 模式）推送一路 RTP/PS over TCP 流，用于验证 SRS 的 GB 收流能力。

流程（与 SRS v8 文档一致）：
  1. POST {api}/gb/v1/publish/  {"id": <streamId>, "ssrc": <十进制SSRC>}   申请收流会话
     SRS 返回 {"code":0,"port":9000,"is_tcp":true}
  2. 立刻 TCP 连接该端口，按 RFC4571（2 字节大端长度 + RTP 包）推送 PS 流
     RTP 载荷为 MPEG-PS（GB28181 的 PS 流），PT=96，90kHz 时基

用法：
  python3 srs_gb_push.py <api_host> <api_port> <media_host> <media_port> <ps_file> <streamId> <ssrc> [seconds]
"""
import json
import socket
import struct
import sys
import time
import urllib.request

CHUNK = 1400          # 每个 RTP 包的 PS 载荷上限
CLOCK = 90000         # 90kHz
PAYLOAD_TYPE = 96


def publish(api_host, api_port, stream_id, ssrc):
    url = "http://%s:%d/gb/v1/publish/" % (api_host, api_port)
    body = json.dumps({"id": stream_id, "ssrc": str(ssrc)}).encode("utf-8")
    req = urllib.request.Request(url, data=body, method="POST",
                                headers={"Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=8) as resp:
        text = resp.read().decode("utf-8", "replace")
    print("  publish -> " + text)
    obj = json.loads(text)
    if obj.get("code") != 0:
        raise SystemExit("publish failed: " + text)
    return int(obj["port"]), bool(obj.get("is_tcp"))


def main():
    if len(sys.argv) < 8:
        raise SystemExit(__doc__)
    api_host, api_port = sys.argv[1], int(sys.argv[2])
    media_host, media_port = sys.argv[3], int(sys.argv[4])
    ps_file, stream_id = sys.argv[5], sys.argv[6]
    ssrc = int(sys.argv[7])
    seconds = float(sys.argv[8]) if len(sys.argv) > 8 else 30.0

    with open(ps_file, "rb") as f:
        data = f.read()
    print("  ps file: %s (%d bytes)" % (ps_file, len(data)))

    # ffmpeg 的 MPEG-PS 封装把 H.264 放在 private stream 2（PES 流 ID 0xE2），
    # 而 GB28181 / SRS 的 PS 解析要求视频 PES 流 ID 为 0xE0，否则报
    # "Invalid PS header for GB28181 : Invalid PS stream 0x1 0xe2"。
    # 这里做一次字节级修正，只改 PES 起始码后的流 ID。
    fixed = data.replace(b"\x00\x00\x01\xe2", b"\x00\x00\x01\xe0")
    n = data.count(b"\x00\x00\x01\xe2")
    if n:
        print("  patched PES stream id 0xE2 -> 0xE0: %d 处" % n)
        data = fixed

    port, is_tcp = publish(api_host, api_port, stream_id, ssrc)
    if not is_tcp:
        raise SystemExit("SRS 未返回 TCP 媒体端口")
    # SRS 返回的是容器内端口；这里允许显式指定对外端口
    target_port = media_port if media_port else port
    print("  SRS media port = %d (use %d)" % (port, target_port))

    sock = socket.create_connection((media_host, target_port), timeout=10)
    sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
    print("  TCP connected to %s:%d, pushing..." % (media_host, target_port))

    seq = 0
    total = 0
    start = time.time()
    pos = 0
    while time.time() - start < seconds:
        if pos >= len(data):
            pos = 0
            time.sleep(0.5)          # 循环播放，留一点间隔
        block = data[pos:pos + CHUNK]
        pos += len(block)

        ts = int((time.time() - start) * CLOCK) & 0xFFFFFFFF
        seq = (seq + 1) & 0xFFFF
        rtp = struct.pack("!BBHII", 0x80, PAYLOAD_TYPE, seq, ts, ssrc & 0xFFFFFFFF) + block
        sock.sendall(struct.pack("!H", len(rtp)) + rtp)   # RFC4571
        total += len(rtp)
        time.sleep(0.004)

    print("  done, sent %d bytes" % total)
    sock.close()


if __name__ == "__main__":
    main()

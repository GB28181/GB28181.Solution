#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
GB28181 模拟设备（测试专用）
===========================================================================

用途
    注册到 GB28181.Server 平台，模拟真实摄像机/下级平台的完整信令行为，
    用于在没有真实设备的情况下做端到端联调。

支持的信令
    - REGISTER        注册（并按周期刷新）
    - Keepalive       心跳（MESSAGE + Notify/Keepalive）
    - Catalog         目录查询响应（可配置多个通道）
    - DeviceStatus    设备状态查询响应
    - DeviceInfo      设备信息查询响应
    - RecordInfo      录像文件检索响应
    - INVITE          点播/回放应答（100 Trying + 200 OK + SDP），并应答 ACK/BYE
    - 其它 MESSAGE/OPTIONS 等一律回 200 OK

仅依赖 Python 标准库。
"""

import argparse
import os
import random
import re
import socket
import struct
import sys
import threading
import time
from xml.sax.saxutils import escape

# --------------------------------------------------------------------- 日志


def log(*args):
    print(time.strftime("[%Y-%m-%d %H:%M:%S]"), *args, flush=True)


# ------------------------------------------------------------------- SIP 解析

CRLF = "\r\n"


def new_tag():
    return "%08x" % random.getrandbits(32)


def new_branch():
    return "z9hG4bK%016x" % random.getrandbits(64)


class SipMessage(object):
    """极简 SIP 消息解析：只取首行、头部表与原始消息体"""

    def __init__(self, data):
        idx = data.find(b"\r\n\r\n")
        if idx >= 0:
            head_bytes, body_bytes = data[:idx], data[idx + 4:]
        else:
            idx = data.find(b"\n\n")
            if idx >= 0:
                head_bytes, body_bytes = data[:idx], data[idx + 2:]
            else:
                head_bytes, body_bytes = data, b""

        text = head_bytes.decode("latin-1")
        lines = text.replace("\r\n", "\n").split("\n")
        self.start = lines[0].strip() if lines else ""
        self.header_list = []
        self.headers = {}
        for line in lines[1:]:
            if not line.strip() or ":" not in line:
                continue
            k, v = line.split(":", 1)
            k, v = k.strip(), v.strip()
            self.header_list.append((k, v))
            self.headers.setdefault(k.lower(), v)

        self.raw_body = body_bytes
        self.is_response = self.start.startswith("SIP/2.0")

    @property
    def method(self):
        return self.start.split(" ")[0].upper() if self.start else ""

    @property
    def status_code(self):
        if not self.is_response:
            return 0
        parts = self.start.split(" ")
        return int(parts[1]) if len(parts) > 1 and parts[1].isdigit() else 0

    def body_text(self, encoding):
        try:
            return self.raw_body.decode(encoding, "replace")
        except Exception:
            return self.raw_body.decode("utf-8", "replace")

    def cmd_type(self, encoding):
        m = re.search(r"<CmdType>\s*([A-Za-z]+)\s*</CmdType>", self.body_text(encoding))
        return m.group(1) if m else ""

    def sn(self, encoding):
        m = re.search(r"<SN>\s*(\d+)\s*</SN>", self.body_text(encoding))
        return m.group(1) if m else "1"


# --------------------------------------------------------------------- 模拟器


# ------------------------------------------------------------------ 媒体发流


class RtpStreamer(object):
    """
    把一段 PS（MPEG-2 Program Stream）码流按 RTP 打包，发到平台在 INVITE SDP 里声明的收流地址。

    GB28181 媒体面约定：
      - 载荷为 PS 封装，RTP 载荷类型 96，时钟频率 90000
      - 设备主动往 INVITE 的 c= / m= 指定地址发流（不是往自己 200 OK 里声明的地址）

    发送节奏按“时间轴驱动”：每发一块就按该块占用的时长 sleep，
    RTP 时间戳直接取“已发送时长 × 90000”，因此跨循环也不会回退。
    """

    CHUNK = 1400        # 单个 RTP 包的载荷上限（12 字节 RTP 头之外）
    CLOCK = 90000       # PS 时钟频率

    def __init__(self, path, dst_ip, dst_port, ssrc, payload_type=96):
        self.path = path
        self.dst = (dst_ip, dst_port)
        self.ssrc = ssrc & 0xFFFFFFFF
        self.payload_type = payload_type & 0x7F
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.seq = random.randint(1, 60000)
        self.running = False
        self.thread = None
        self._data = b""
        self._bps = 1.0
        self.sent_packets = 0
        self.sent_bytes = 0

    def prepare(self):
        """读入码流文件，返回字节数"""
        with open(self.path, "rb") as f:
            self._data = f.read()
        if not self._data:
            raise ValueError("码流文件为空: " + self.path)
        return len(self._data)

    def start(self, duration_seconds=3.0, loop=True):
        """duration_seconds：码流文件对应的时长，用于推算发送码率"""
        self._bps = max(1.0, len(self._data) / float(max(0.1, duration_seconds)))
        self.running = True
        self.thread = threading.Thread(target=self._run, kwargs={"loop": loop}, daemon=True)
        self.thread.start()

    def stop(self):
        self.running = False

    def stats(self):
        return self.sent_packets, self.sent_bytes

    def _run(self, loop=True):
        pos = 0
        start = time.time()
        try:
            while self.running:
                if pos >= len(self._data):
                    if not loop:
                        break
                    pos = 0
                block = self._data[pos:pos + self.CHUNK]
                pos += len(block)

                # 时间戳 = 已发送时长 × 90000，单调递增，不随循环回退
                ts = int((time.time() - start) * self.CLOCK) & 0xFFFFFFFF
                packet = struct.pack("!BBHII", 0x80, self.payload_type,
                                     self.seq & 0xFFFF, ts, self.ssrc) + block
                try:
                    self.sock.sendto(packet, self.dst)
                    self.sent_packets += 1
                    self.sent_bytes += len(block)
                except Exception:
                    pass
                self.seq = (self.seq + 1) & 0xFFFF

                # 按码率节流，贴近真实设备的发送节奏
                target = start + self.sent_bytes / self._bps
                delay = target - time.time()
                if delay > 0:
                    time.sleep(min(delay, 0.2))
        finally:
            try:
                self.sock.close()
            except Exception:
                pass


class TsStreamer(object):
    """
    把一段 MPEG-TS 码流以 UDP 直接推给流媒体服务器（SRS 的 stream_caster mpegts_over_udp 收流口）。

    与 RtpStreamer 的区别：
      - 不做 RTP 封装，直接发 MPEG-TS 裸流（每个 UDP 包装 7 个 188 字节 TS 包）
      - 用途：演示「SRS 作为收流转发节点」——SRS 收到该 TS/UDP 流后，
        在同一台 SRS 上形成 live/[stream]，再由 vhost 的 forward 转发给下游服务器。
    发送节奏同样按码率节流，贴近真实设备。
    """

    TS_PKT = 188
    PKTS_PER_DATAGRAM = 7
    CHUNK = TS_PKT * PKTS_PER_DATAGRAM      # 1316，保证按 TS 包对齐

    def __init__(self, path, dst_ip, dst_port):
        self.path = path
        self.dst = (dst_ip, dst_port)
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.running = False
        self.thread = None
        self._data = b""
        self._bps = 1.0
        self.sent_packets = 0
        self.sent_bytes = 0

    def prepare(self):
        """读入 TS 码流文件，返回字节数"""
        with open(self.path, "rb") as f:
            self._data = f.read()
        if not self._data:
            raise ValueError("TS 码流文件为空: " + self.path)
        return len(self._data)

    def start(self, duration_seconds=3.0, loop=True):
        self._bps = max(1.0, len(self._data) / float(max(0.1, duration_seconds)))
        self.running = True
        self.thread = threading.Thread(target=self._run, kwargs={"loop": loop}, daemon=True)
        self.thread.start()

    def stop(self):
        self.running = False

    def stats(self):
        return self.sent_packets, self.sent_bytes

    def _run(self, loop=True):
        pos = 0
        start = time.time()
        try:
            while self.running:
                if pos >= len(self._data):
                    if not loop:
                        break
                    pos = 0
                block = self._data[pos:pos + self.CHUNK]
                pos += len(block)
                try:
                    self.sock.sendto(block, self.dst)
                    self.sent_packets += 1
                    self.sent_bytes += len(block)
                except Exception:
                    pass
                target = start + self.sent_bytes / self._bps
                delay = target - time.time()
                if delay > 0:
                    time.sleep(min(delay, 0.2))
        finally:
            try:
                self.sock.close()
            except Exception:
                pass


class Simulator(object):

    def __init__(self, args):
        self.args = args
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        self.sock.bind((args.local_ip, args.local_port))
        self.sock.settimeout(1.0)

        self.platform_ep = (args.platform_host, args.platform_port)
        self.cseq = 1
        self.call_id = "%s@%s" % (new_tag() + new_tag(), args.local_ip)
        self.from_tag = new_tag()
        self.to_tag = {}
        self.running = True
        self.channels = self._parse_channels(args.channels)
        # 国标 y= 惯例是 10 位十进制（首位 0）；这里用 int 保存，发 RTP 时直接用。
        # 固定 SSRC 是为了让流媒体服务器上的流名稳定（ZLM 用 SSRC 的十六进制作为流名），
        # 否则每次重启模拟器播放地址都会变。传 --ssrc 0 则每次随机。
        self.ssrc = int(args.ssrc) if int(args.ssrc) > 0 else int(
            "0" + str(random.randint(100000000, 999999999)))
        self.streamer = None
        # SRS「收流转发」用例：另以 MPEG-TS over UDP 推一路给 SRS
        self.ts_streamer = None
        # 移动位置上报（订阅后按周期主动发 Notify）
        self.position_running = False
        self.position_interval = 10
        self.position_thread = None

    # ------------------------------------------------------------ 参数解析
    @staticmethod
    def _parse_channels(value):
        """'id:name,id:name' -> [(id, name)]；只给 id 时自动命名"""
        result = []
        for i, item in enumerate(value.split(",")):
            item = item.strip()
            if not item:
                continue
            if ":" in item:
                cid, name = item.split(":", 1)
            else:
                cid, name = item, "模拟通道%d" % (i + 1)
            result.append((cid.strip(), name.strip()))
        return result

    # ------------------------------------------------------------ 发送工具
    def send_bytes(self, data, to=None):
        try:
            self.sock.sendto(data, to or self.platform_ep)
        except Exception as e:
            log("发送失败:", e)

    def _encode_body(self, xml_text):
        if not xml_text:
            return b""
        try:
            return xml_text.encode(self.args.body_encoding)
        except Exception:
            return xml_text.encode("utf-8")

    def _banner(self):
        return "GB28181-Simulator/1.0"

    def _via(self):
        return "SIP/2.0/UDP %s:%d;rport;branch=%s" % (
            self.args.local_ip, self.args.local_port, new_branch())

    def send_response(self, req, code=200, reason="OK", body="",
                      content_type=None, add_contact=False):
        body_bytes = self._encode_body(body) if isinstance(body, str) else (body or b"")
        lines = ["SIP/2.0 %d %s" % (code, reason)]

        # Via 需要逐条原样回填
        vias = [v for (k, v) in req.header_list if k.lower() == "via"]
        if not vias and "via" in req.headers:
            vias = [req.headers["via"]]
        for v in vias:
            lines.append("Via: " + v)

        lines.append("From: " + req.headers.get("from", ""))
        to = req.headers.get("to", "")
        if "tag=" not in to:
            to = to + ";tag=" + new_tag()
        lines.append("To: " + to)
        lines.append("Call-ID: " + req.headers.get("call-id", ""))
        lines.append("CSeq: " + req.headers.get("cseq", ""))
        if add_contact:
            lines.append("Contact: <sip:%s@%s:%d>" % (
                self.args.device_id, self.args.local_ip, self.args.local_port))
        lines.append("User-Agent: " + self._banner())
        if content_type:
            lines.append("Content-Type: " + content_type)
        elif body_bytes:
            lines.append("Content-Type: Application/MANSCDP+xml")
        lines.append("Content-Length: %d" % len(body_bytes))
        lines.append("")
        lines.append("")

        self.send_bytes((CRLF.join(lines)).encode("latin-1") + body_bytes)
        log("<<< 响应 %d %s (%s, %d bytes)" % (
            code, reason, req.method or req.start.split(" ")[1], len(body_bytes)))

    def send_request(self, method, body="", content_type=None,
                     contact=False, expires=None, event=None):
        self.cseq += 1
        uri = "sip:%s@%s:%d" % (self.args.platform_id,
                                self.args.platform_host, self.args.platform_port)
        local_uri = "sip:%s@%s" % (self.args.device_id, self.args.platform_id)

        lines = ["%s %s SIP/2.0" % (method, uri)]
        lines.append("Via: " + self._via())
        lines.append("From: <%s>;tag=%s" % (local_uri, self.from_tag))
        lines.append("To: <%s>" % local_uri)
        lines.append("Call-ID: %s" % self.call_id)
        lines.append("CSeq: %d %s" % (self.cseq, method))
        if contact:
            lines.append("Contact: <sip:%s@%s:%d>" % (
                self.args.device_id, self.args.local_ip, self.args.local_port))
        if expires is not None:
            lines.append("Expires: %d" % expires)
        if event:
            lines.append("Event: " + event)
        lines.append("Max-Forwards: 70")
        lines.append("User-Agent: " + self._banner())

        body_bytes = self._encode_body(body) if isinstance(body, str) else (body or b"")
        if content_type:
            lines.append("Content-Type: " + content_type)
        elif body_bytes:
            lines.append("Content-Type: Application/MANSCDP+xml")
        lines.append("Content-Length: %d" % len(body_bytes))
        lines.append("")
        lines.append("")

        self.send_bytes((CRLF.join(lines)).encode("latin-1") + body_bytes)
        log(">>> 请求 %s (CSeq=%d, %d bytes)" % (method, self.cseq, len(body_bytes)))

    # ------------------------------------------------------------ XML 构造
    def _xml_head(self):
        return '<?xml version="1.0" encoding="%s"?>' % self.args.body_encoding.upper()

    def build_catalog(self, sn):
        items = []
        for cid, name in self.channels:
            items.append(
                "  <Item>\n"
                "    <DeviceID>%s</DeviceID>\n"
                "    <Name>%s</Name>\n"
                "    <Manufacturer>Simulator</Manufacturer>\n"
                "    <Model>SIM-IPC-200</Model>\n"
                "    <Owner>SimOwner</Owner>\n"
                "    <CivilCode>340200</CivilCode>\n"
                "    <Address>%s</Address>\n"
                "    <Parental>0</Parental>\n"
                "    <ParentID>%s</ParentID>\n"
                "    <RegisterWay>1</RegisterWay>\n"
                "    <Secrecy>0</Secrecy>\n"
                "    <Status>ON</Status>\n"
                "    <Longitude>%.6f</Longitude>\n"
                "    <Latitude>%.6f</Latitude>\n"
                "  </Item>" % (cid, escape(name), escape(self.args.address), self.args.device_id,
                                self.args.longitude, self.args.latitude))
        return (self._xml_head() + "\n"
                "<Response>\n"
                "  <CmdType>Catalog</CmdType>\n"
                "  <SN>%s</SN>\n"
                "  <DeviceID>%s</DeviceID>\n"
                "  <SumNum>%d</SumNum>\n"
                "  <DeviceList Num=\"%d\">\n%s\n  </DeviceList>\n"
                "</Response>" % (sn, self.args.device_id, len(self.channels),
                                 len(self.channels), "\n".join(items)))

    def build_device_status(self, sn):
        return (self._xml_head() + "\n"
                "<Response>\n"
                "  <CmdType>DeviceStatus</CmdType>\n"
                "  <SN>%s</SN>\n"
                "  <DeviceID>%s</DeviceID>\n"
                "  <Result>OK</Result>\n"
                "  <Online>ONLINE</Online>\n"
                "  <Status>OK</Status>\n"
                "  <Encode>ON</Encode>\n"
                "  <Record>OFF</Record>\n"
                "  <DeviceTime>%s</DeviceTime>\n"
                "</Response>" % (sn, self.args.device_id, time.strftime("%Y-%m-%dT%H:%M:%S")))

    def build_device_info(self, sn):
        return (self._xml_head() + "\n"
                "<Response>\n"
                "  <CmdType>DeviceInfo</CmdType>\n"
                "  <SN>%s</SN>\n"
                "  <DeviceID>%s</DeviceID>\n"
                "  <Result>OK</Result>\n"
                "  <DeviceName>%s</DeviceName>\n"
                "  <Manufacturer>Simulator</Manufacturer>\n"
                "  <Model>SIM-IPC-200</Model>\n"
                "  <Firmware>1.0.0</Firmware>\n"
                "  <Channel>%d</Channel>\n"
                "</Response>" % (sn, self.args.device_id,
                                 escape(self.args.device_name), len(self.channels)))

    def build_record_info(self, sn):
        now = time.time()
        items = []
        for i in range(2):
            begin = now - (i + 1) * 3600
            end = begin + 1800
            items.append(
                "  <Item>\n"
                "    <DeviceID>%s</DeviceID>\n"
                "    <Name>模拟录像%d</Name>\n"
                "    <FilePath>%s</FilePath>\n"
                "    <Address>%s</Address>\n"
                "    <StartTime>%s</StartTime>\n"
                "    <EndTime>%s</EndTime>\n"
                "    <Secrecy>0</Secrecy>\n"
                "    <Type>time</Type>\n"
                "  </Item>" % (self.args.device_id, i + 1,
                               "sim://%s/%d" % (self.args.device_id, i + 1),
                               escape(self.args.address),
                               time.strftime("%Y-%m-%dT%H:%M:%S", time.localtime(begin)),
                               time.strftime("%Y-%m-%dT%H:%M:%S", time.localtime(end))))
        return (self._xml_head() + "\n"
                "<Response>\n"
                "  <CmdType>RecordInfo</CmdType>\n"
                "  <SN>%s</SN>\n"
                "  <DeviceID>%s</DeviceID>\n"
                "  <Name>%s</Name>\n"
                "  <SumNum>%d</SumNum>\n"
                "  <RecordList Num=\"%d\">\n%s\n  </RecordList>\n"
                "</Response>" % (sn, self.args.device_id,
                                 escape(self.args.device_name), len(items),
                                 len(items), "\n".join(items)))

    def build_keepalive(self):
        return (self._xml_head() + "\n"
                "<Notify>\n"
                "  <CmdType>Keepalive</CmdType>\n"
                "  <SN>%d</SN>\n"
                "  <DeviceID>%s</DeviceID>\n"
                "  <Status>OK</Status>\n"
                "</Notify>" % (random.randint(1, 9999), self.args.device_id))

    @staticmethod
    def _session_name(sdp_text, default="Play"):
        for line in sdp_text.replace("\r", "").split("\n"):
            if line.startswith("s="):
                v = line[2:].strip()
                if v:
                    return v
        return default

    def build_sdp(self, session_name):
        return ("v=0" + CRLF +
                "o=%s 0 0 IN IP4 %s" % (self.args.device_id, self.args.media_ip) + CRLF +
                "s=%s" % session_name + CRLF +
                "c=IN IP4 %s" % self.args.media_ip + CRLF +
                "t=0 0" + CRLF +
                "m=video %d RTP/AVP 96" % self.args.media_port + CRLF +
                "a=recvonly" + CRLF +
                "a=rtpmap:96 PS/90000" + CRLF +
                "y=%s" % self.ssrc + CRLF)

    # ------------------------------------------------------------ 消息处理
    def handle(self, data, addr):
        msg = SipMessage(data)

        if msg.is_response:
            log("<<< 收到响应 %s from %s:%d" % (msg.start, addr[0], addr[1]))
            return

        method = msg.method
        old = (addr[0], addr[1])
        if old != self.platform_ep:
            # 平台可能从其它端口回信（例如 SIP 服务绑定端口），以实际来源为准
            log("!!! 平台地址变更: %s -> %s" % (self.platform_ep, old))
            self.platform_ep = old

        log(">>> 收到请求 %s from %s:%d" % (method, addr[0], addr[1]))

        if method == "REGISTER":
            self.send_response(msg, 200, "OK", add_contact=True)

        elif method == "MESSAGE":
            self.send_response(msg, 200, "OK")
            cmd = msg.cmd_type(self.args.body_encoding)
            sn = msg.sn(self.args.body_encoding)
            log("     MESSAGE CmdType=%s SN=%s" % (cmd or "(空)", sn))
            if cmd == "Catalog":
                self.send_request("MESSAGE", self.build_catalog(sn))
            elif cmd == "DeviceStatus":
                self.send_request("MESSAGE", self.build_device_status(sn))
            elif cmd == "DeviceInfo":
                self.send_request("MESSAGE", self.build_device_info(sn))
            elif cmd == "RecordInfo":
                self.send_request("MESSAGE", self.build_record_info(sn))
            elif cmd == "MobilePosition":
                # 移动位置订阅：Interval>0 开始按周期上报；Interval=0（或缺失）表示停止
                interval = self._int_element(msg.body_text(self.args.body_encoding), "Interval", 0)
                self.set_position_report(interval)
            elif cmd in ("DeviceControl", "ConfigDownload", "PresetQuery", "Alarm"):
                pass  # 回 200 OK 即完成
            else:
                log("     未识别的 CmdType，仅回 200 OK")

        elif method == "INVITE":
            # 先回 100 Trying，再回 200 OK + SDP
            self.send_response(msg, 100, "Trying")
            body = msg.body_text(self.args.body_encoding)
            session = self._session_name(body)
            sdp = self.build_sdp(session)
            log("     INVITE s=%s，应答媒体 %s:%d" % (
                session, self.args.media_ip, self.args.media_port))
            self.send_response(msg, 200, "OK", sdp, "application/sdp", add_contact=True)
            # 媒体面：往平台在 INVITE 里声明的收流地址发 PS/RTP
            self.start_stream(body)

        elif method in ("ACK", "BYE", "CANCEL"):
            if method == "ACK":
                log("     收到 ACK，点播链路建立完成")
            else:
                self.send_response(msg, 200, "OK")
                self.stop_stream("收到 " + method)

        elif method == "OPTIONS":
            self.send_response(msg, 200, "OK", add_contact=True)

        else:
            self.send_response(msg, 200, "OK")

    # ------------------------------------------------------------ 媒体发流控制
    @staticmethod
    def parse_remote_sdp(sdp_text, default_ssrc=0):
        """
        从对端（平台）INVITE 的 SDP 中取出收流地址与端口。
        返回 (ip, port, ssrc)；取不到的项为 None / 0。
        """
        ip, port, ssrc = None, 0, default_ssrc
        for raw in sdp_text.replace("\r", "").split("\n"):
            line = raw.strip()
            if line.startswith("c="):
                parts = line.split()
                if len(parts) >= 3:
                    ip = parts[2]
            elif line.startswith("m=video"):
                parts = line.split()
                if len(parts) >= 2 and parts[1].isdigit():
                    port = int(parts[1])
            elif line.startswith("y="):
                v = line[2:].strip()
                if v.isdigit():
                    ssrc = int(v)
        return ip, port, ssrc

    def start_stream(self, sdp_text):
        if not self.args.stream_enabled:
            log("     发流已关闭（--no-stream），跳过")
            return
        ip, port, remote_ssrc = self.parse_remote_sdp(sdp_text, self.ssrc)
        if not ip or port <= 0:
            log("     发起流：INVITE 的 SDP 中没有可用收流地址，跳过发流")
            return

        # 收流地址取平台在 INVITE 里声明的地址（这是国标的方向约定）；
        # 但 SSRC 用设备自己的 —— 平台在 INVITE 里也会给一个 y=，那是它每次会话随机生成的，
        # 若采用它，流媒体服务器上的流名就会每次都变。设备以自己的 y= 为准，流名才稳定。
        ssrc = self.ssrc
        if remote_ssrc and remote_ssrc != ssrc:
            log("     注：平台 INVITE 指定 SSRC=%d，设备按自身 SSRC=%d 发送" % (remote_ssrc, ssrc))

        self.stop_stream("新的点播请求")
        try:
            s = RtpStreamer(self.args.stream_file, ip, port, ssrc, self.args.rtp_payload)
            size = s.prepare()
        except Exception as e:
            log("     发起流失败: %s" % e)
            return

        s.start(duration_seconds=self.args.stream_duration)
        self.streamer = s
        log("     >>> 开始发流：目标 %s:%d，PS 码流 %d 字节，SSRC=%d，载荷=%d"
            % (ip, port, size, ssrc, self.args.rtp_payload))

    def stop_stream(self, reason=""):
        if self.streamer is not None:
            pkt, nbytes = self.streamer.stats()
            self.streamer.stop()
            self.streamer = None
            log("     <<< 停止发流%s（已发 %d 包 / %d 字节）"
                % (("（%s）" % reason) if reason else "", pkt, nbytes))

    # ------------------------------------------------------------ SRS 收流转发：TS over UDP 推流
    def start_ts_stream(self):
        """把码流以 MPEG-TS over UDP 推给 SRS 的 mpegts_over_udp 收流口（独立于 INVITE 点播）"""
        try:
            s = TsStreamer(self.args.ts_stream_file, self.args.ts_stream_host,
                           self.args.ts_stream_port)
            size = s.prepare()
        except Exception as e:
            log("     TS 推流未启动: %s" % e)
            return
        s.start(duration_seconds=self.args.ts_stream_duration)
        self.ts_streamer = s
        log("     >>> 已启动 TS/UDP 推流：目标 %s:%d，TS 码流 %d 字节"
            % (self.args.ts_stream_host, self.args.ts_stream_port, size))

    # ------------------------------------------------------------ 移动位置上报
    @staticmethod
    def _int_element(text, name, default=0):
        """取 <name>123</name> 形式的整数值"""
        m = re.search(r"<%s>\s*(\d+)\s*</%s>" % (name, name), text or "")
        return int(m.group(1)) if m else default

    def build_position_notify(self, lon, lat):
        """移动设备位置信息通知（Notify + CmdType=MobilePosition）"""
        return (self._xml_head() + "\n"
                "<Notify>\n"
                "  <CmdType>MobilePosition</CmdType>\n"
                "  <SN>%d</SN>\n"
                "  <DeviceID>%s</DeviceID>\n"
                "  <Time>%s</Time>\n"
                "  <Longitude>%.6f</Longitude>\n"
                "  <Latitude>%.6f</Latitude>\n"
                "  <Speed>%.1f</Speed>\n"
                "  <Direction>%.0f</Direction>\n"
                "  <Altitude>%.1f</Altitude>\n"
                "</Notify>" % (random.randint(1, 9999), self.args.device_id,
                               time.strftime("%Y-%m-%dT%H:%M:%S"),
                               lon, lat, 12.5, 90.0, 45.0))

    def set_position_report(self, interval_seconds):
        """平台下发订阅：>0 开始按周期上报，<=0 停止"""
        self.stop_position_report("重新订阅")
        if interval_seconds <= 0:
            log("     移动位置订阅：停止上报（Interval=0）")
            return
        interval_seconds = max(1, min(int(interval_seconds), 3600))
        self.position_interval = interval_seconds
        self.position_running = True
        self.position_thread = threading.Thread(target=self.position_loop, daemon=True)
        self.position_thread.start()
        log("     移动位置订阅：每 %d 秒上报一次" % interval_seconds)

    def stop_position_report(self, reason=""):
        if not self.position_running:
            return
        self.position_running = False
        self.position_thread = None
        log("     移动位置上报已停止%s" % (("（%s）" % reason) if reason else ""))

    def position_loop(self):
        # 以天安门为基准点缓慢移动，便于在界面上看出坐标在变
        base_lon, base_lat = 116.397128, 39.916527
        step = 0
        while self.position_running and self.running:
            step += 1
            lon = base_lon + step * 0.00010
            lat = base_lat + step * 0.00005
            try:
                self.send_request("MESSAGE", self.build_position_notify(lon, lat))
                log("     >>> 上报位置：经度 %.6f，纬度 %.6f" % (lon, lat))
            except Exception as e:
                log("     位置上报告失败: %s" % e)
            for _ in range(self.position_interval):
                if not (self.position_running and self.running):
                    return
                time.sleep(1)

    # ------------------------------------------------------------ 后台任务
    def keepalive_loop(self):
        while self.running:
            time.sleep(self.args.keepalive_interval)
            if not self.running:
                return
            try:
                self.send_request("MESSAGE", self.build_keepalive())
            except Exception as e:
                log("心跳发送失败:", e)

    def register_loop(self):
        while self.running:
            try:
                self.send_request("REGISTER", contact=True, expires=self.args.expires)
            except Exception as e:
                log("注册发送失败:", e)
            # 分段睡眠，便于快速退出
            for _ in range(self.args.register_interval):
                if not self.running:
                    return
                time.sleep(1)

    # ------------------------------------------------------------ 主循环
    def run(self):
        log("=" * 66)
        log("GB28181 模拟设备启动")
        log("  本机        : %s:%d (UDP)" % (self.args.local_ip, self.args.local_port))
        log("  平台        : %s:%d" % (self.args.platform_host, self.args.platform_port))
        log("  平台编码    : %s" % self.args.platform_id)
        log("  设备编码    : %s" % self.args.device_id)
        log("  安装位置    : %s (%.6f, %.6f)" % (
            self.args.address, self.args.longitude, self.args.latitude))
        log("  通道        : %s" % ", ".join(
            "%s(%s)" % (cid, name) for cid, name in self.channels))
        log("  媒体地址    : %s:%d" % (self.args.media_ip, self.args.media_port))
        log("  消息体编码  : %s" % self.args.body_encoding)
        log("  媒体发流    : %s" % (
            ("开启，码流文件 %s（约 %.1fs，载荷 %d）"
             % (self.args.stream_file, self.args.stream_duration, self.args.rtp_payload))
            if self.args.stream_enabled else "已关闭"))
        log("  SRS 收流转发: %s" % (
            ("TS/UDP 推流到 %s:%d，码流 %s"
             % (self.args.ts_stream_host, self.args.ts_stream_port, self.args.ts_stream_file))
            if self.args.ts_stream_port > 0 else "未开启"))
        log("=" * 66)

        threading.Thread(target=self.register_loop, daemon=True).start()
        threading.Thread(target=self.keepalive_loop, daemon=True).start()

        # SRS 收流转发用例：与点播无关，启动后就一直往 SRS 的 TS 收流口推
        if self.args.ts_stream_port > 0:
            self.start_ts_stream()

        while self.running:
            try:
                data, addr = self.sock.recvfrom(65535)
            except socket.timeout:
                continue
            except Exception as e:
                log("接收异常:", e)
                continue
            try:
                self.handle(data, addr)
            except Exception as e:
                log("处理消息异常:", repr(e))


# ------------------------------------------------------------------------ 入口


def main():
    p = argparse.ArgumentParser(description="GB28181 模拟设备")
    p.add_argument("--platform-host", default=os.environ.get("GB_PLATFORM_HOST", "192.168.197.31"))
    p.add_argument("--platform-port", type=int, default=int(os.environ.get("GB_PLATFORM_PORT", "5061")))
    p.add_argument("--platform-id", default=os.environ.get("GB_PLATFORM_ID", "34020000002000000001"))
    p.add_argument("--local-ip", default=os.environ.get("GB_LOCAL_IP", "192.168.197.31"))
    p.add_argument("--local-port", type=int, default=int(os.environ.get("GB_LOCAL_PORT", "5062")))
    p.add_argument("--device-id", default=os.environ.get("GB_DEVICE_ID", "34020000001320000001"))
    p.add_argument("--device-name", default=os.environ.get("GB_DEVICE_NAME", "模拟摄像机"))
    p.add_argument("--address", default=os.environ.get("GB_ADDRESS", "测试安装地址"))
    p.add_argument("--longitude", type=float,
                   default=float(os.environ.get("GB_LONGITUDE", "116.397128")),
                   help="设备安装经度（WGS84），随目录上报，供控制台「设备位置」地图打点")
    p.add_argument("--latitude", type=float,
                   default=float(os.environ.get("GB_LATITUDE", "39.916527")),
                   help="设备安装纬度（WGS84）")
    p.add_argument("--channels", default=os.environ.get(
        "GB_CHANNELS",
        "34020000001320000001:模拟通道一,34020000001320000002:模拟通道二"))
    p.add_argument("--media-ip", default=os.environ.get("GB_MEDIA_IP", "192.168.197.31"))
    p.add_argument("--media-port", type=int, default=int(os.environ.get("GB_MEDIA_PORT", "9000")))
    # 媒体发流
    p.add_argument("--stream-file", default=os.environ.get("GB_STREAM_FILE", "/app/media/sample.ps"))
    p.add_argument("--stream-duration", type=float,
                   default=float(os.environ.get("GB_STREAM_DURATION", "3")),
                   help="码流文件对应时长(秒)，用于推算发送码率")
    p.add_argument("--rtp-payload", type=int, default=int(os.environ.get("GB_RTP_PAYLOAD", "96")))
    p.add_argument("--ssrc", default=os.environ.get("GB_SSRC", "0100000001"),
                   help="固定 SSRC（10 位十进制）；传 0 则每次随机。"
                        "流媒体服务器以 SSRC 十六进制作为流名，固定后播放地址才稳定")
    p.add_argument("--no-stream", dest="stream_enabled", action="store_false", default=True,
                   help="关闭媒体发流（只跑信令）")
    # SRS「收流转发」用例：另以 MPEG-TS over UDP 推一路给 SRS 的收流口
    p.add_argument("--ts-stream-host", default=os.environ.get("GB_TS_HOST", ""),
                   help="SRS 收流地址（TS over UDP）；置空或有 --ts-stream-port=0 时不推")
    p.add_argument("--ts-stream-port", type=int, default=int(os.environ.get("GB_TS_PORT", "0")),
                   help="SRS 的 stream_caster(mpegts_over_udp).listen 端口，0=不推")
    p.add_argument("--ts-stream-file", default=os.environ.get("GB_TS_FILE", "/app/media/sample.ts"))
    p.add_argument("--ts-stream-duration", type=float,
                   default=float(os.environ.get("GB_TS_DURATION", "3")),
                   help="TS 码流文件对应时长(秒)，用于推算发送码率")
    p.add_argument("--keepalive-interval", type=int, default=5)
    p.add_argument("--register-interval", type=int, default=60)
    p.add_argument("--expires", type=int, default=3600)
    p.add_argument("--body-encoding", default=os.environ.get("GB_BODY_ENCODING", "gb2312"))
    args = p.parse_args()

    sim = Simulator(args)
    try:
        sim.run()
    except KeyboardInterrupt:
        sim.running = False
        log("已停止。")


if __name__ == "__main__":
    main()

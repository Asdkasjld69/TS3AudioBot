#!/usr/bin/env python3
"""radio_search — 搜索网络电台并验证可播性。

数据来自 radio-browser.info 的公开镜像（无需账号），列出的同时并发探测
每条流的真实可达状态，避免把目录里"看起来正常"的死链接丢给用户。

用法：
    radio_search.py search <关键词> [--country CN] [--language chinese]
                            [--tag jazz] [--order clickcount|votes|name]
                            [--limit N] [--no-probe]
    radio_search.py top [--country CN] [--limit N] [--no-probe]
    radio_search.py probe <url>

只做 GET 查询与 HEAD 式探测，不下载媒体、不上报点击。
"""

import argparse
import json
import socket
import ssl
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from concurrent.futures import ThreadPoolExecutor

# radio-browser 的公共镜像。实测本机只有 de1/de2 的**明文 HTTP** 可用，
# HTTPS 会在 TLS 握手阶段被重置，所以这里固定 http://。
MIRRORS = [
    "http://de1.api.radio-browser.info",
    "http://de2.api.radio-browser.info",
]
UA = "TS3AudioBot-radio-skill/1.0 (+ts3audiobot)"
PROBE_UA = (
    "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 "
    "(KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
)

# 目录接口单次响应超过约 6.6KB 会被重置（按内容特征而非大小），
# 因此每页只取 5 条，靠分页凑够用户要的数量。
PAGE_SIZE = 5
MAX_LIMIT = 12

PROBE_TIMEOUT = 5.0
PROBE_BYTES = 4096
PROBE_WORKERS = 8
PLAYLIST_TIMEOUT = 4.0

PLAYLIST_TYPES = (
    "application/vnd.apple.mpegurl",
    "application/x-mpegurl",
    "audio/x-mpegurl",
    "audio/mpegurl",
)
AUDIO_TYPES = (
    "audio/",
    "application/ogg",
    "application/octet-stream",
    "video/mp2t",
)


class RadioError(RuntimeError):
    pass


# ---------------------------------------------------------------- 目录查询


class Directory:
    def __init__(self):
        self._mirror = None

    def _fetch(self, path, timeout=12):
        """按镜像顺序取 JSON，容忍小响应体被中途重置。"""
        order = MIRRORS[:]
        if self._mirror in order:
            order.remove(self._mirror)
            order.insert(0, self._mirror)

        last = None
        for base in order:
            for attempt in range(2):
                try:
                    req = urllib.request.Request(
                        base + path,
                        headers={"User-Agent": UA, "Accept": "application/json"},
                    )
                    with urllib.request.urlopen(req, timeout=timeout) as resp:
                        raw = _read_all(resp)
                    self._mirror = base
                    return json.loads(raw.decode("utf-8"))
                except Exception as exc:  # 网络、TLS、截断、JSON 都可能
                    last = exc
                    time.sleep(0.4 * (attempt + 1))
        raise RadioError("电台目录暂时取不到数据（%s）" % _short(last))

    def search(self, params):
        return self._fetch("/json/stations/search?" + urllib.parse.urlencode(params))

    def collect(self, params, limit):
        """分页拉取直到凑够 limit 条或没有更多。"""
        out, seen = [], set()
        offset = 0
        while len(out) < limit:
            page = dict(params)
            page["limit"] = PAGE_SIZE
            page["offset"] = offset
            try:
                batch = self.search(page)
            except RadioError:
                if out:
                    break
                raise
            if not isinstance(batch, list) or not batch:
                break
            added = 0
            for station in batch:
                key = station.get("stationuuid")
                if not key or key in seen:
                    continue
                seen.add(key)
                out.append(station)
                added += 1
                if len(out) >= limit:
                    break
            if added == 0:
                break
            offset += PAGE_SIZE
            time.sleep(0.15)
        return out


def _read_all(resp):
    chunks = []
    while True:
        block = resp.read(4096)
        if not block:
            break
        chunks.append(block)
    return b"".join(chunks)


def _short(exc):
    text = "%s: %s" % (type(exc).__name__, exc)
    return text[:80]


# ---------------------------------------------------------------- 可播性探测


def probe_stream(url, timeout=PROBE_TIMEOUT):
    """探测一条流：返回 (状态, 说明, 详情)。

    状态：ok / playlist_ok / fail。
    对 HLS 与 m3u 播放列表再做一次分片验证——只拿到播放列表 200
    并不代表真正能出声。
    """
    if not url:
        return ("fail", "没有流地址", "")
    started = time.time()
    try:
        req = urllib.request.Request(
            url,
            headers={"User-Agent": PROBE_UA, "Accept": "*/*", "Icy-MetaData": "1"},
        )
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            status = resp.status
            ctype = (resp.headers.get("Content-Type") or "").split(";")[0].strip().lower()
            body = resp.read(PROBE_BYTES)
            final = resp.geturl()

        if status != 200:
            return ("fail", "HTTP %s" % status, "")

        lowered = ctype.lower()
        is_playlist = (
            any(t in lowered for t in PLAYLIST_TYPES)
            or url.lower().split("?")[0].endswith((".m3u8", ".m3u"))
            or body[:7] == b"#EXTM3U"
        )

        if is_playlist:
            seg_ok, seg_note = _probe_playlist_segment(url, body, final)
            if not seg_ok:
                return ("fail", "播放列表有效但分片拉不到：%s" % seg_note, ctype)
            return ("playlist_ok", "HLS 正常", ctype)

        if not body:
            return ("fail", "服务器没有返回音频数据", ctype)

        if lowered and not any(t in lowered for t in AUDIO_TYPES):
            # 200 但返回 HTML/JSON 之类，几乎都是错误页或需登录
            if b"<html" in body[:512].lower() or b"<!doctype" in body[:512].lower():
                return ("fail", "返回的是网页而不是音频", ctype)
            return ("fail", "内容类型不是音频（%s）" % (ctype or "未知"), ctype)

        if len(body) < 256:
            return ("fail", "数据太短，可能已断流", ctype)

        elapsed = time.time() - started
        if elapsed > timeout * 0.5:
            return ("ok", "可播（响应偏慢 %.1fs）" % elapsed, ctype)
        return ("ok", "可播", ctype)

    except urllib.error.HTTPError as exc:
        return ("fail", "HTTP %s" % exc.code, "")
    except urllib.error.URLError as exc:
        reason = exc.reason
        if isinstance(reason, socket.timeout):
            return ("fail", "连接超时", "")
        name = getattr(reason, "strerror", None) or str(reason)
        if "Name or service" in str(name):
            return ("fail", "域名解析失败", "")
        if "Network is unreachable" in str(name):
            return ("fail", "网络不可达", "")
        if "reset by peer" in str(name).lower():
            return ("fail", "连接被重置", "")
        return ("fail", _short(exc), "")
    except (socket.timeout, TimeoutError):
        return ("fail", "连接超时", "")
    except ssl.SSLError:
        return ("fail", "TLS 握手失败", "")
    except Exception as exc:
        return ("fail", _short(exc), "")


def _probe_playlist_segment(url, body, final_url):
    """拉播放列表里的第一个分片，确认真的能取到媒体数据。"""
    text = body.decode("utf-8", "replace")
    segments = [
        line.strip()
        for line in text.splitlines()
        if line.strip() and not line.strip().startswith("#")
    ]
    if not segments:
        return (False, "播放列表里没有分片")

    segment = urllib.parse.urljoin(final_url or url, segments[0])
    try:
        req = urllib.request.Request(
            segment, headers={"User-Agent": PROBE_UA, "Accept": "*/*"}
        )
        with urllib.request.urlopen(req, timeout=PLAYLIST_TIMEOUT) as resp:
            data = resp.read(2048)
        if not data:
            return (False, "分片为空")
        return (True, "")
    except Exception as exc:
        return (False, _short(exc))


def probe_many(stations):
    """并发探测，返回与输入同序的结果列表。"""
    urls = [station_url(s) for s in stations]
    with ThreadPoolExecutor(max_workers=PROBE_WORKERS) as pool:
        return list(pool.map(probe_stream, urls))


# ---------------------------------------------------------------- 渲染


def station_url(station):
    return (station.get("url_resolved") or station.get("url") or "").strip()


def field(station, key, default=""):
    value = station.get(key)
    if value is None:
        return default
    if isinstance(value, str):
        return value.strip()
    return str(value)


def fmt_bitrate(station):
    raw = field(station, "bitrate")
    try:
        value = int(float(raw))
    except (TypeError, ValueError):
        return ""
    # 目录里有 2kbps、0kbps 这类明显填错的条目，低于 8kbps 一律不显示，
    # 免得把“AAC+ 2kbps”当成真实规格报给用户。
    return "%dkbps" % value if value >= 8 else ""


def fmt_format(station):
    codec = field(station, "codec").upper()
    if codec in ("", "UNKNOWN"):
        codec = "HLS" if field(station, "hls") == "1" else "未知"
    bits = " ".join(x for x in (codec, fmt_bitrate(station)) if x)
    return bits


def fmt_place(station):
    # 只报国家。state 字段多数是旧式威妥玛拼音（Kwangtung、Kwangsi），
    # 中文频道里报出来反而制造噪声；国家为空时才退回 state。
    country = field(station, "country")
    if country:
        return country
    return field(station, "state")


def fmt_votes(station):
    votes = field(station, "votes")
    clicks = field(station, "clickcount")
    bits = []
    if votes and votes != "0":
        bits.append("%s票" % votes)
    if clicks and clicks != "0":
        bits.append("%s次点击" % clicks)
    return " · ".join(bits)


def clean(text):
    """去掉控制字符与多余空白，避免脏名字撑破聊天消息。"""
    out = []
    for ch in text:
        if ch in "\r\n\t":
            out.append(" ")
        elif ch.isprintable():
            out.append(ch)
    return " ".join("".join(out).split())


def render(index, station, result):
    status, note, _ctype = result
    mark = {"ok": "●", "playlist_ok": "●", "fail": "○"}[status]
    name = clean(field(station, "name")) or "(无名字)"
    lines = ["%d. %s %s %s" % (index, name, mark, note)]

    meta = [fmt_format(station), fmt_place(station), fmt_votes(station)]
    meta = [m for m in meta if m]
    if meta:
        lines.append("   " + " · ".join(meta))

    url = station_url(station)
    if url:
        lines.append("   " + url)
    return "\n".join(lines)


# ---------------------------------------------------------------- 子命令


def cmd_search(directory, args):
    params = {}
    keyword = (args.keyword or "").strip()
    if keyword:
        params["name"] = keyword
    if args.country:
        params["countrycode"] = args.country.upper()
    if args.language:
        params["language"] = args.language
    if args.tag:
        params["tag"] = args.tag
    if not (keyword or args.country or args.language or args.tag):
        raise RadioError("至少给一个关键词或筛选条件（--country/--language/--tag）")

    params["order"] = args.order
    params["reverse"] = "true"
    params["hidebroken"] = "true"

    limit = clamp_limit(args.limit)
    stations = directory.collect(params, limit)
    render_list(stations, args, header_for(args, keyword))


def cmd_top(directory, args):
    params = {"order": "clickcount", "reverse": "true", "hidebroken": "true"}
    if args.country:
        params["countrycode"] = args.country.upper()
    limit = clamp_limit(args.limit)
    stations = directory.collect(params, limit)
    where = " " + args.country.upper() if args.country else ""
    render_list(stations, args, "【热门电台%s】" % where)


def cmd_probe(directory, args):
    target = (args.target or "").strip()
    if not target:
        raise RadioError("缺少要探测的地址")
    status, note, ctype = probe_stream(target, timeout=args.timeout)
    label = "可播" if status != "fail" else "不可达"
    print("地址：" + target)
    print("状态：" + label + ("" if note == label else " — " + note))
    if ctype:
        print("类型：" + ctype)


def clamp_limit(value):
    try:
        n = int(value)
    except (TypeError, ValueError):
        return 8
    return max(1, min(n, MAX_LIMIT))


def header_for(args, keyword):
    bits = []
    if keyword:
        bits.append("「%s」" % keyword)
    if args.country:
        bits.append(args.country.upper())
    if args.language:
        bits.append(args.language)
    if args.tag:
        bits.append("#" + args.tag)
    return "【电台搜索】" + " ".join(bits)


def render_list(stations, args, header):
    if not stations:
        print(header)
        print("没有找到电台。")
        return

    if args.no_probe:
        print("%s · 共 %d 条（未验证可播性）" % (header, len(stations)))
        for idx, station in enumerate(stations, 1):
            print(render(idx, station, ("ok", "未探测", "")))
        return

    started = time.time()
    results = probe_many(stations)
    good = sum(1 for r in results if r[0] != "fail")
    elapsed = time.time() - started

    print("%s · 共 %d 条 · %d 条可播（探测 %.1fs）"
          % (header, len(stations), good, elapsed))
    if good == 0:
        print("这次列出的电台全都连不上。可以降低 --limit 重试，或换关键词。")
    for idx, (station, result) in enumerate(zip(stations, results), 1):
        print(render(idx, station, result))


# ---------------------------------------------------------------- 命令行


def build_parser():
    parser = argparse.ArgumentParser(
        prog="radio_search",
        description="搜索网络电台并验证可播性",
    )
    sub = parser.add_subparsers(dest="command")

    search = sub.add_parser("search", help="按关键词/国家/语言/标签搜索")
    search.add_argument("keyword", nargs="?", default="")
    search.add_argument("--country", help="国家代码，如 CN、JP、US")
    search.add_argument("--language", help="语言，如 chinese、english")
    search.add_argument("--tag", help="标签，如 jazz、news、classical")
    search.add_argument("--order", default="clickcount",
                        choices=["clickcount", "votes", "name", "bitrate"])
    search.add_argument("--limit", default=8)
    search.add_argument("--no-probe", action="store_true", help="跳过可播性探测")
    search.set_defaults(func=cmd_search)

    top = sub.add_parser("top", help="最热门电台")
    top.add_argument("--country", help="国家代码")
    top.add_argument("--limit", default=8)
    top.add_argument("--no-probe", action="store_true")
    top.set_defaults(func=cmd_top)

    probe = sub.add_parser("probe", help="单独探测一个流地址")
    probe.add_argument("target")
    probe.add_argument("--timeout", type=float, default=PROBE_TIMEOUT)
    probe.set_defaults(func=cmd_probe)

    return parser


def main(argv):
    parser = build_parser()
    args = parser.parse_args(argv)
    if not getattr(args, "command", None):
        parser.print_help()
        return 1

    directory = Directory()
    try:
        args.func(directory, args)
    except RadioError as exc:
        print("错误：" + str(exc), file=sys.stderr)
        return 2
    except urllib.error.URLError as exc:
        print("网络错误：" + str(exc), file=sys.stderr)
        return 3
    except KeyboardInterrupt:
        return 130
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))

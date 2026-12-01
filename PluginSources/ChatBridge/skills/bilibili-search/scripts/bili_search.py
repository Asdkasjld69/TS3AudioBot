#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""B 站搜索命令行工具（仅依赖 Python 3 标准库）。

数据全部来自 api.bilibili.com 的公开接口，游客态可用：
  * 先访问 www.bilibili.com 拿 buvid3 游客 cookie
  * 再从 /x/web-interface/nav 取 WBI 签名密钥
  * 搜索走 /x/web-interface/wbi/search/type（视频/用户/直播/番剧/影视）
  * 综合搜索走 /x/web-interface/search/all/v2

只做 GET，不登录、不写入、不下载媒体。

用法示例：
  bili_search.py search 电车
  bili_search.py search 电车 --type video --order pubdate --duration 2
  bili_search.py search 孤独摇滚 --type bangumi
  bili_search.py search 罗翔 --type user
  bili_search.py hot
  bili_search.py rank --rid 4
  bili_search.py video BV1vih16PEHZ
  bili_search.py related BV1vih16PEHZ
"""

import argparse
import hashlib
import html
import json
import re
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import http.cookiejar
from datetime import datetime

API = "https://api.bilibili.com"
WWW = "https://www.bilibili.com/"
UA = (
    "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 "
    "(KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
)
REFERER = "https://www.bilibili.com/"

# WBI mixinKey 置换表（2023 起固定，B 站前端同一张表）
MIXIN_TAB = [
    46, 47, 18, 2, 53, 8, 23, 32, 15, 50, 10, 31, 58, 3, 45, 35, 27, 43, 5, 49,
    33, 9, 42, 19, 29, 28, 14, 39, 12, 38, 41, 13, 37, 48, 7, 16, 24, 55, 40,
    61, 26, 17, 0, 1, 60, 51, 30, 4, 22, 25, 54, 21, 56, 59, 6, 63, 57, 62, 11,
    36, 20, 34, 44, 52,
]

TYPE_MAP = {
    "video": "video",
    "user": "bili_user",
    "live": "live",
    "bangumi": "media_bangumi",
    "film": "media_ft",
    "all": "all",
}

ORDER_HELP = {
    "totalrank": "综合排序",
    "click": "播放最多",
    "pubdate": "最新发布",
    "dm": "弹幕最多",
    "stow": "收藏最多",
    "duration": "时长最长",
}

DURATION_HELP = {
    1: "10 分钟以下",
    2: "10-30 分钟",
    3: "30-60 分钟",
    4: "60 分钟以上",
}


class BiliError(RuntimeError):
    pass


class BiliClient:
    def __init__(self):
        self._new_session()
        self._mixin_key = None
        self._bootstrapped = False

    # ---------------------------------------------------------------- session

    def _new_session(self):
        self.cookies = http.cookiejar.CookieJar()
        self.opener = urllib.request.build_opener(
            urllib.request.HTTPCookieProcessor(self.cookies)
        )
        self._bootstrapped = False
        self._mixin_key = None

    def _headers(self, referer=REFERER):
        return {
            "User-Agent": UA,
            "Referer": referer,
            "Accept": "application/json, text/plain, */*",
            "Accept-Language": "zh-CN,zh;q=0.9,en;q=0.8",
            "Origin": "https://www.bilibili.com",
        }

    def _raw_get(self, url, referer=REFERER):
        req = urllib.request.Request(url, headers=self._headers(referer))
        with self.opener.open(req, timeout=20) as resp:
            return resp.read()

    def bootstrap(self):
        """拿游客 cookie（buvid3）。失败不致命，搜索接口可能仍然可用。"""
        if self._bootstrapped:
            return
        self._bootstrapped = True
        try:
            self._raw_get(WWW)
        except Exception:
            pass

    # ---------------------------------------------------------------- wbi

    def _get_mixin_key(self):
        if self._mixin_key:
            return self._mixin_key
        self.bootstrap()
        data = self._api_json("/x/web-interface/nav")
        wbi = (data.get("data") or {}).get("wbi_img") or {}
        img = (wbi.get("img_url") or "").rsplit("/", 1)[-1].split(".")[0]
        sub = (wbi.get("sub_url") or "").rsplit("/", 1)[-1].split(".")[0]
        raw = img + sub
        if len(raw) < 64:
            raise BiliError("拿不到 WBI 签名密钥（nav 返回异常）")
        self._mixin_key = "".join(raw[i] for i in MIXIN_TAB)[:32]
        return self._mixin_key

    def _sign(self, params):
        mixin_key = self._get_mixin_key()
        p = {k: v for k, v in params.items() if v is not None}
        p["wts"] = int(time.time())
        items = sorted(p.items())
        # WBI 要求过滤 !'()* 这几个字符
        safe = [
            (k, str(v).translate(str.maketrans("", "", "!'()*")))
            for k, v in items
        ]
        query = urllib.parse.urlencode(safe)
        p["w_rid"] = hashlib.md5((query + mixin_key).encode("utf-8")).hexdigest()
        return p

    # ---------------------------------------------------------------- api

    def _api_json(self, path, params=None, wbi=False):
        self.bootstrap()
        p = dict(params or {})
        if wbi:
            p = self._sign(p)
        url = API + path
        if p:
            url += "?" + urllib.parse.urlencode(sorted(p.items()))
        raw = self._raw_get(url)
        try:
            return json.loads(raw.decode("utf-8"))
        except ValueError:
            raise BiliError("接口返回的不是 JSON（可能被风控）: " + url)

    def api(self, path, params=None, wbi=False):
        last = None
        for attempt in range(3):
            try:
                j = self._api_json(path, params, wbi=wbi)
            except (urllib.error.URLError, BiliError) as exc:
                last = exc
                time.sleep(0.8 * (attempt + 1))
                continue
            code = j.get("code")
            if code in (0, -101):  # -101 = 未登录，nav 正常返回 wbi keys
                # code=0 也可能是风控占位：data 里只有 v_voucher、没有任何
                # 载荷。B 站按 search_type 分级下发，换 cookie/重试都不会解，
                # 直接抛给调用方降级到不需要签名的旧接口。
                data = j.get("data")
                if isinstance(data, dict) and data.get("v_voucher"):
                    raise BiliError("接口返回风控凭证 v_voucher：" + path)
                return j
            last = BiliError("code=%s %s" % (code, j.get("message")))
            if code in (-352, -412, -403):
                # 风控：重建 cookie/密钥后重试
                self._new_session()
                time.sleep(1.2 * (attempt + 1))
                continue
            break
        raise BiliError(str(last) if last else "接口调用失败")

    # ---------------------------------------------------------------- helpers

    def search_type(self, search_type, keyword, page=1, order=None,
                    duration=None, tids=None):
        params = {
            "search_type": search_type,
            "keyword": keyword,
            "page": page,
        }
        if order:
            params["order"] = order
        if duration:
            params["duration"] = duration
        if tids:
            params["tids"] = tids
        # 首选 WBI 签名接口，但实测它已对 video/live/bangumi 等类型
        # 返回 v_voucher 风控占位（见 API-NOTES.md），此时必须降级到旧的
        # search/type：它不要签名、只要游客 cookie，且各类型都还有数据。
        try:
            j = self.api("/x/web-interface/wbi/search/type", params, wbi=True)
            data = j.get("data")
            if isinstance(data, dict) and data.get("result") is not None:
                return j
        except BiliError:
            pass
        return self.api("/x/web-interface/search/type", params, wbi=False)

    def search_all(self, keyword, page=1):
        return self.api(
            "/x/web-interface/search/all/v2",
            {"keyword": keyword, "page": page},
        )


# ---------------------------------------------------------------- formatting

_TAG_RE = re.compile(r"<[^>]+>")


def clean(text):
    if not text:
        return ""
    return " ".join(html.unescape(_TAG_RE.sub("", str(text))).split())


def fmt_count(n):
    try:
        n = int(n)
    except (TypeError, ValueError):
        return "?"
    if n >= 100000000:
        return "%.1f亿" % (n / 100000000.0)
    if n >= 10000:
        return "%.1f万" % (n / 10000.0)
    return str(n)


def fmt_duration(value):
    if value is None or value == "":
        return "?"
    if isinstance(value, str) and ":" in value:
        return value
    try:
        sec = int(value)
    except (TypeError, ValueError):
        return str(value)
    if sec >= 3600:
        return "%d:%02d:%02d" % (sec // 3600, sec % 3600 // 60, sec % 60)
    return "%d:%02d" % (sec // 60, sec % 60)


def fmt_total(n):
    """B 站搜索的 numResults 上限就是 1000，到了上限不能当成真实总量。"""
    try:
        n = int(n)
    except (TypeError, ValueError):
        return "?"
    return "1000+" if n >= 1000 else str(n)


def fmt_date(ts):
    try:
        return datetime.fromtimestamp(int(ts)).strftime("%Y-%m-%d")
    except (TypeError, ValueError, OSError):
        return ""


def abs_url(url):
    if not url:
        return ""
    if url.startswith("//"):
        return "https:" + url
    return url


def video_link(item):
    bvid = item.get("bvid")
    if bvid:
        return "https://www.bilibili.com/video/" + bvid
    aid = item.get("aid")
    if aid:
        return "https://www.bilibili.com/video/av" + str(aid)
    return clean(item.get("arcurl") or item.get("url") or "")


def normalize_video_id(value):
    """接受 BV 号、av 号、完整链接，返回 (bvid 或 '', aid 或 0)。"""
    if not value:
        raise BiliError("缺少视频 ID")
    m = re.search(r"(BV[0-9A-Za-z]{10})", value)
    if m:
        return m.group(1), 0
    m = re.search(r"av(\d+)", value, re.IGNORECASE)
    if m:
        return "", int(m.group(1))
    if value.isdigit():
        return "", int(value)
    raise BiliError("无法识别的视频 ID: " + value)


# ---------------------------------------------------------------- renderers

def render_video(item, idx):
    title = clean(item.get("title")) or "(无标题)"
    up = clean(
        item.get("author")
        or item.get("uname")
        or (item.get("owner") or {}).get("name")
    ) or "?"
    stat = item.get("stat") or {}
    dur = fmt_duration(item.get("duration"))
    play = fmt_count(item.get("play") if item.get("play") is not None else stat.get("view"))
    date = fmt_date(item.get("pubdate") or item.get("senddate"))
    meta = [dur, play + "播放"]
    if date:
        meta.append(date)
    line = "%d. %s\n   %s | %s\n   %s" % (
        idx, title, up, " · ".join(meta), video_link(item)
    )
    return line


def render_user(item, idx):
    name = clean(item.get("uname")) or "?"
    fans = fmt_count(item.get("fans"))
    videos = fmt_count(item.get("videos"))
    level = item.get("level")
    sign = clean(item.get("usign"))
    verify = clean((item.get("official_verify") or {}).get("desc"))
    meta = ["粉丝 " + fans, "投稿 " + videos]
    if level:
        meta.append("Lv%s" % level)
    if verify:
        meta.append(verify)
    line = "%d. %s（%s）\n   https://space.bilibili.com/%s" % (
        idx, name, " · ".join(meta), item.get("mid")
    )
    if sign:
        line += "\n   签名：" + (sign[:80] + ("…" if len(sign) > 80 else ""))
    return line


def render_live(item, idx):
    name = clean(item.get("uname")) or "?"
    room = item.get("roomid") or item.get("id")
    meta = []
    if item.get("cate_name"):
        meta.append(clean(item["cate_name"]))
    if item.get("attentions") is not None:
        meta.append("关注 " + fmt_count(item.get("attentions")))
    if item.get("is_live"):
        meta.append("直播中")
    line = "%d. %s" % (idx, name)
    if meta:
        line += "（%s）" % " · ".join(meta)
    if room:
        line += "\n   https://live.bilibili.com/%s" % room
    return line


def render_bangumi(item, idx):
    title = clean(item.get("title")) or "?"
    meta = []
    if item.get("season_type_name"):
        meta.append(clean(item["season_type_name"]))
    if item.get("areas"):
        meta.append(clean(item["areas"]))
    if item.get("styles"):
        meta.append(clean(item["styles"]))
    if item.get("index_show"):
        meta.append(clean(item["index_show"]))
    url = item.get("goto_url") or item.get("url") or ""
    if not url and item.get("season_id"):
        url = "https://www.bilibili.com/bangumi/season/" + str(item["season_id"])
    line = "%d. %s" % (idx, title)
    if meta:
        line += "\n   " + " · ".join(meta)
    if url:
        line += "\n   " + url
    return line


def render_video_detail(data):
    title = clean(data.get("title")) or "(无标题)"
    owner = clean((data.get("owner") or {}).get("name")) or "?"
    stat = data.get("stat") or {}
    meta = [
        data.get("bvid") or "av" + str(data.get("aid", "")),
        "UP 主 " + owner,
        fmt_duration(data.get("duration")),
        fmt_count(stat.get("view")) + "播放",
        fmt_count(stat.get("danmaku")) + "弹幕",
        fmt_count(stat.get("like")) + "点赞",
        fmt_count(stat.get("coin")) + "投币",
        fmt_count(stat.get("favorite")) + "收藏",
    ]
    if data.get("pubdate"):
        meta.append(fmt_date(data["pubdate"]))
    lines = ["【视频】" + title, " · ".join(meta)]
    desc = clean(data.get("desc"))
    if desc:
        lines.append("简介：" + (desc[:200] + ("…" if len(desc) > 200 else "")))
    pages = data.get("pages") or []
    if pages:
        p = pages[0]
        extra = "分P %d 个：P1 %s" % (len(pages), clean(p.get("part")) or "?")
        if len(pages) > 1:
            extra += "；P2 %s" % (clean(pages[1].get("part")) or "?")
        lines.append(extra)
    lines.append("https://www.bilibili.com/video/" + (data.get("bvid") or ""))
    return "\n".join(lines)


# ---------------------------------------------------------------- commands

def cmd_search(client, args):
    keyword = args.keyword.strip()
    if not keyword:
        raise BiliError("关键词为空")
    limit = max(1, min(args.limit, 20))
    kind = TYPE_MAP[args.type]

    if kind == "all":
        j = client.search_all(keyword, page=args.page)
        data = j.get("data") or {}
        groups = {}
        for block in data.get("result") or []:
            rt = block.get("result_type")
            groups[rt] = block.get("data")

        out = ["【综合搜索】「%s」 · 共 %s 条" % (keyword, fmt_total(data.get("numResults")))]
        rendered = 0
        order = ["video", "bili_user", "media_bangumi", "media_ft", "live_room", "live_user"]
        for rt in order:
            items = groups.get(rt)
            if not items:
                continue
            if isinstance(items, dict):
                items = items.get("result") or []
            if not isinstance(items, list):
                continue
            label = {
                "video": "视频", "bili_user": "用户", "media_bangumi": "番剧",
                "media_ft": "影视", "live_room": "直播间", "live_user": "主播",
            }.get(rt, rt)
            out.append("")
            out.append("—— %s ——" % label)
            n = 0
            for item in items:
                if n >= min(3, limit):
                    break
                n += 1
                rendered += 1
                if rt == "video":
                    out.append(render_video(item, n))
                elif rt == "bili_user":
                    out.append(render_user(item, n))
                elif rt in ("live_room", "live_user"):
                    out.append(render_live(item, n))
                else:
                    out.append(render_bangumi(item, n))
        if rendered == 0:
            out.append("没有找到结果。")
        print("\n".join(out))
        return

    j = client.search_type(
        kind, keyword, page=args.page, order=args.order,
        duration=args.duration, tids=args.tids,
    )
    data = j.get("data") or {}
    items = data.get("result")
    if kind == "live" and isinstance(items, dict):
        items = (items.get("live_room") or []) + (items.get("live_user") or [])
    if not isinstance(items, list):
        items = []

    total = data.get("numResults")
    label = {
        "video": "视频", "bili_user": "用户", "live": "直播",
        "media_bangumi": "番剧", "media_ft": "影视",
    }.get(kind, kind)
    header = "【%s搜索】「%s」 · 共 %s 条 · 第 %s 页" % (
        label, keyword, fmt_total(total), data.get("page", args.page)
    )
    if args.order:
        header += " · " + ORDER_HELP.get(args.order, args.order)
    if args.duration:
        header += " · " + DURATION_HELP.get(int(args.duration), str(args.duration))
    print(header)

    if not items:
        print("没有找到结果。")
        return

    for idx, item in enumerate(items[:limit], 1):
        if kind == "video":
            print(render_video(item, idx))
        elif kind == "bili_user":
            print(render_user(item, idx))
        elif kind == "live":
            print(render_live(item, idx))
        else:
            print(render_bangumi(item, idx))


def cmd_hot(client, args):
    j = client.api("/x/web-interface/search/square", {"limit": args.limit})
    trending = ((j.get("data") or {}).get("trending") or {})
    items = trending.get("list") or []
    print("【B 站热搜】")
    if not items:
        print("现在拿不到热搜。")
        return
    for idx, item in enumerate(items[: args.limit], 1):
        name = clean(item.get("show_name") or item.get("keyword"))
        heat = item.get("heat_score")
        line = "%d. %s" % (idx, name)
        if heat:
            line += "（热度 %s）" % fmt_count(heat)
        print(line)


def cmd_rank(client, args):
    j = client.api("/x/web-interface/ranking/v2", {"rid": args.rid, "type": "all"})
    data = j.get("data") or {}
    items = data.get("list") or []
    names = {
        0: "全站", 1: "动画", 3: "音乐", 4: "游戏", 5: "娱乐", 36: "科技",
        119: "鬼畜", 129: "舞蹈", 155: "时尚", 160: "生活", 168: "国创相关",
        181: "影视", 188: "数码", 202: "资讯", 211: "美食", 217: "动物圈",
        223: "汽车", 234: "运动", 249: "生活兴趣",
    }
    print("【排行榜 · %s】" % names.get(args.rid, "rid=%s" % args.rid))
    if not items:
        print("现在拿不到排行榜。")
        return
    for idx, item in enumerate(items[: args.limit], 1):
        title = clean(item.get("title"))
        owner = clean((item.get("owner") or {}).get("name"))
        stat = item.get("stat") or {}
        print("%d. %s\n   %s | %s播放 | %s\n   %s" % (
            idx, title, owner, fmt_count(stat.get("view")),
            fmt_duration(item.get("duration")), video_link(item),
        ))


def cmd_popular(client, args):
    j = client.api("/x/web-interface/popular", {"ps": args.limit, "pn": 1})
    items = ((j.get("data") or {}).get("list") or [])
    print("【热门视频】")
    for idx, item in enumerate(items[: args.limit], 1):
        title = clean(item.get("title"))
        owner = clean((item.get("owner") or {}).get("name"))
        stat = item.get("stat") or {}
        print("%d. %s\n   %s | %s播放 | %s\n   %s" % (
            idx, title, owner, fmt_count(stat.get("view")),
            fmt_duration(item.get("duration")), video_link(item),
        ))


def cmd_video(client, args):
    bvid, aid = normalize_video_id(args.id)
    params = {"bvid": bvid} if bvid else {"aid": aid}
    j = client.api("/x/web-interface/view", params)
    data = j.get("data")
    if not data:
        raise BiliError("没有查到该视频")
    print(render_video_detail(data))


def cmd_related(client, args):
    bvid, aid = normalize_video_id(args.id)
    params = {"bvid": bvid} if bvid else {"aid": aid}
    j = client.api("/x/web-interface/archive/related", params)
    items = j.get("data") or []
    print("【相关视频】")
    if not items:
        print("没有相关推荐。")
        return
    for idx, item in enumerate(items[: args.limit], 1):
        print(render_video(item, idx))


# ---------------------------------------------------------------- main

def build_parser():
    p = argparse.ArgumentParser(
        description="B 站搜索（api.bilibili.com 公开接口，游客可用）",
        formatter_class=argparse.RawDescriptionHelpFormatter,
    )
    sub = p.add_subparsers(dest="command")

    s = sub.add_parser("search", help="按关键词搜索")
    s.add_argument("keyword", help="搜索关键词")
    s.add_argument("--type", choices=sorted(TYPE_MAP), default="video",
                   help="结果类型：video/user/live/bangumi/film/all（默认 video）")
    s.add_argument("--page", type=int, default=1, help="页码，从 1 开始")
    s.add_argument("--limit", type=int, default=8, help="最多显示几条（1-20）")
    s.add_argument("--order", choices=sorted(ORDER_HELP),
                   help="视频排序：totalrank/click/pubdate/dm/stow/duration")
    s.add_argument("--duration", type=int, choices=[1, 2, 3, 4],
                   help="视频时长过滤：1=<10min 2=10-30min 3=30-60min 4=>60min")
    s.add_argument("--tids", type=int, help="分区 ID，如 4=游戏 36=科技 223=汽车")
    s.set_defaults(func=cmd_search)

    h = sub.add_parser("hot", help="B 站热搜")
    h.add_argument("--limit", type=int, default=10)
    h.set_defaults(func=cmd_hot)

    r = sub.add_parser("rank", help="排行榜")
    r.add_argument("--rid", type=int, default=0, help="分区 ID，0=全站")
    r.add_argument("--limit", type=int, default=10)
    r.set_defaults(func=cmd_rank)

    pop = sub.add_parser("popular", help="热门视频")
    pop.add_argument("--limit", type=int, default=10)
    pop.set_defaults(func=cmd_popular)

    v = sub.add_parser("video", help="视频详情")
    v.add_argument("id", help="BV 号 / av 号 / 视频链接")
    v.set_defaults(func=cmd_video)

    rel = sub.add_parser("related", help="相关推荐")
    rel.add_argument("id", help="BV 号 / av 号 / 视频链接")
    rel.add_argument("--limit", type=int, default=8)
    rel.set_defaults(func=cmd_related)

    return p


def main(argv):
    parser = build_parser()
    args = parser.parse_args(argv)
    if not getattr(args, "command", None):
        parser.print_help()
        return 1
    client = BiliClient()
    try:
        args.func(client, args)
    except BiliError as exc:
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

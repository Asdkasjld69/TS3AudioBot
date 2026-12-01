# B 站公开接口实测记录

实测时间：2026-11-26，游客态（未登录），来源 IP 为普通数据中心网络。
复测：2026-12-01（`wbi/search/type` 风控升级，见下）。
测试脚本：`scripts/bili_search.py`。接口都在 `https://api.bilibili.com` 下。

范围说明：B 站内部接口数以百计，其中大量需要登录或触发风控。本记录覆盖
「搜索 / 发现 / 视频详情」这一条链路，以及该链路上实际调用到的辅助接口；
不追求全站目录，也不包含任何写操作。下面的「可用」都经过本机实测，
但 B 站改版频繁，维护时请以脚本复测为准。

## 会话准备

1. `GET https://www.bilibili.com/` —— 拿游客 cookie。
   当前返回 `buvid3`、`b_nut`；`buvid3` 是搜索接口不返回 412 的关键。
2. `GET /x/web-interface/nav` —— 取 WBI 密钥。
   未登录时 `code=-101`，但 `data.wbi_img` 仍然正常：
   ```json
   {"isLogin": false,
    "wbi_img": {"img_url": "https://i0.hdslb.com/bfs/wbi/<img_key>.png",
                "sub_url": "https://i0.hdslb.com/bfs/wbi/<sub_key>.png"}}
   ```

### WBI 签名

- 取两个文件名（去掉扩展名）拼成 64 字符的 `raw_key`。
- 按固定置换表取前 32 位得到 `mixin_key`（表见 `bili_search.py` 的
  `MIXIN_TAB`，与 B 站前端一致）。
- 参数加 `wts=<秒级时间戳>`，按 key 排序后 `urlencode`；
  值里的 `!'()*` 必须删掉。
- `w_rid = md5(query + mixin_key)`。
- 最终参数里带上 `wts` 与 `w_rid`。

### 请求头

必须带浏览器 UA 和 `Referer: https://www.bilibili.com/`，否则容易 412。
脚本使用 Chrome 131 的 UA。

## 实测可用的接口

### 搜索

- `GET /x/web-interface/search/all/v2?keyword=<kw>&page=<n>`
  - 综合搜索，**无需 cookie** 也能返回数据。
  - `data.result` 是数组，每项 `{result_type, data}`；常见类型：
    `video`、`bili_user`、`media_bangumi`、`media_ft`、`live_room`、
    `live_user`、`article`、`topic`、`card`、`activity`。
  - 每类最多 20 条（`pagesize=20`）。
- `GET /x/web-interface/wbi/search/type?search_type=<t>&keyword=<kw>&page=<n>`
  - 需要 WBI 签名 + 游客 cookie。
  - **2026-12-01 起对 `video`/`live`/`media_bangumi`/`media_ft` 返回
    `code=0` + 只有 `data.v_voucher` 的风控占位**（`bili_user` 仍正常）。
    签名本身有效，是 B 站按类型分级风控；换 cookie/重试都不解。
  - 因此脚本把它当首选、拿不到 `data.result` 时立即降级到下面的 plain 路径。
  - `search_type` 实测可用：`video`、`bili_user`、`live`、
    `media_bangumi`、`media_ft`。
  - 视频附加参数：`order`（`totalrank`/`click`/`pubdate`/`dm`/`stow`/`duration`）、
    `duration`（`1`/`2`/`3`/`4`）、`tids`（分区 ID，如 223=汽车）。
  - 直播的 `data.result` 是对象：`{live_room: [], live_user: [...]}`。
- `GET /x/web-interface/search/type?search_type=<t>&keyword=<kw>&page=<n>`
  - 旧路径，**不需要 WBI 签名**，但仍需游客 cookie。
  - 无 cookie 直接请求返回 **HTTP 412**。2026-12-01 复测：`video`、
    `bili_user`、`live`、`media_bangumi`、`media_ft` 全部正常返回，
    是 WBI 风控后的实际主路径。
- `GET /x/web-interface/search/square?limit=<n>`
  - 热搜。`data.trending.list[]`，每项有 `keyword`、`show_name`、
    `heat_score`。
- `GET /x/web-interface/search/default`
  - 当前默认搜索词（`data.show_name`）。

### 榜单与发现

- `GET /x/web-interface/ranking/v2?rid=<分区>&type=all`
  - 排行榜。`data.list[]`，每项有 `bvid`、`title`、`owner.name`、
    `stat.view`、`duration`（秒）。
  - `rid=0` 全站；常用：1 动画、3 音乐、4 游戏、36 科技、188 数码、
    223 汽车、211 美食。
- `GET /x/web-interface/popular?ps=<n>&pn=<n>`
  - 热门视频。`data.list[]`，字段同排行榜。
- `GET /x/web-interface/online`
  - 各分区当前在线人数（`data.region_count`）。
- `GET /x/web-interface/popular/series/one?number=<期号>`
  - 每周必看。`data.list[]`，字段同热门视频。
- `GET /x/web-interface/newlist?rid=<分区>&ps=<n>&pn=<n>`
  - 分区最新投稿。`data.archives[]`，字段含 `bvid`、`title`、`owner`、`stat`。
- `GET /x/web-interface/ranking/index?day=<3|7|30>`
  - 旧版排行榜，`data` 直接是数组（本次只返回 8 条）。
- `GET /x/web-interface/zone`
  - 当前 IP 的归属地/运营商（`data.addr`、`isp`），用于地域判断。
- `GET /x/web-interface/wbi/search/square?limit=<n>`
  - 热搜的 WBI 版本，返回结构与 plain 版一致。

### 视频与用户

- `GET /x/web-interface/view?bvid=<BV号>` 或 `?aid=<av号>`
  - 视频详情：`title`、`owner`、`stat`（view/danmaku/like/coin/favorite）、
    `duration`（秒）、`pages[]`（分 P 的 `cid`/`part`）、`pic`、`pubdate`。
- `GET /x/web-interface/view/detail?bvid=<BV号>` 或 `?aid=`
  - 聚合详情：`View`、`Card`、`Tags`、`Reply`、`Related`、`Spec`。
- `GET /x/web-interface/archive/related?bvid=<BV号>`
  - 相关推荐，`data[]` 直接是视频数组（字段与排行榜同款：
    `owner.name` + `stat.view`，**没有** `author`/`play` 字段）。
- `GET /x/web-interface/card?mid=<用户 mid>`
  - 用户名片：`card.name`、`card.fans`、`card.sign`、`archive_count`。
- `GET /x/player/playurl?avid=<aid>&cid=<cid>&qn=80&fnval=16`
  - 播放地址（DASH）。`BilibiliResolver` 插件用它取音频轨；
    直链需要 Referer + UA，约 2 小时过期。
- `GET /x/v2/reply?type=1&oid=<aid>&pn=<n>&ps=<n>`
  - 评论列表，游客可用。本 skill 没有使用，记录备查。

## 实测不可用或受限

- `GET /x/web-interface/hotword` —— **404**。热词改用 `search/square`。
- `GET /x/web-interface/search/suggest` —— **404**。搜索建议在
  `s.search.bilibili.com`，不属于本域，未纳入。
- `GET /x/web-interface/search/resource` —— **404**。
- `GET /x/web-interface/wbi/search/all/v2` —— 返回 `data.v_voucher`（风控），
  综合搜索只能用 plain 的 `/x/web-interface/search/all/v2`。
- `GET /x/web-interface/wbi/search/type`（`video`/`live`/`media_bangumi`/
  `media_ft`）—— 同上，`code=0` 但 `data` 只有 `v_voucher`。
  **易被误判为「没有结果」**：脚本曾直接读 `data.result` 得到 `None`，
  于是打印「共 ? 条 / 没有找到结果」。判断成功要同时看 `code` 和
  `data.result`，不能只看 `code`。
- `GET /x/web-interface/dynamic/region?rid=1` —— `code=-404 啥都木有`，
  游客态拿不到分区动态。
- `GET /x/web-interface/archive/stat` —— **404**（bvid 与 aid 都试过）。
  播放量等统计从 `view` 的 `stat` 取。
- `GET /x/space/wbi/arc/search?mid=<mid>&ps=<n>&pn=<n>` ——
  `code=-352 风控校验失败`。游客态拿不到 UP 主投稿列表；
  需要登录 cookie 或更多浏览器指纹参数。
- `search_type=article` —— 返回 `data.v_voucher`（风控），没有结果。
- 所有写操作（点赞、投币、收藏、关注、发弹幕、评论）都需要登录，
  不在本 skill 范围内。
- 番剧/影视的 `playurl` 需要对应版权与会员权限；搜索和详情本身可用。

## 返回字段速查

视频搜索结果（`search_type=video`）常用字段：

```
bvid, aid, title, author, mid, play, danmaku/video_review,
duration ("84:42"), pubdate (unix), pic, description, tag,
typename, typename 分区名, is_union_video
```

用户搜索结果（`search_type=bili_user`）：

```
mid, uname, usign, fans, videos, level, official_verify.desc, upic
```

直播搜索结果（`search_type=live`）：

```
data.result.live_user[]: uid, uname, roomid, attentions, cate_name, is_live
data.result.live_room[]: 同结构，当前经常为空
```

番剧/影视（`media_bangumi` / `media_ft`）：

```
season_id, media_id, title, season_type_name, areas, styles,
index_show ("全12话"), eps[] (id/title/long_title/url), goto_url
```

## 已知行为

- 搜索的 `numResults` 恒显示 1000（接口上限），不是真实总量；
  `numPages` 同理为 50。
- 每页固定 20 条，`page` 从 1 开始。
- 标题里的 `<em class="keyword">…</em>` 是搜索高亮，脚本已剥掉。
- `duration` 在搜索接口里是 `"分:秒"` 字符串，在排行榜/热门/相关里是秒数。
- 短时间高频请求可能得到 `-412`；脚本会重建 cookie 与 WBI 密钥后重试，
  仍失败则明确报错。

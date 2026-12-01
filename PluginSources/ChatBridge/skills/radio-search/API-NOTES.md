# radio-browser 目录接口与探测实测记录

实测时间：2026-12-01，来源 IP 为中国大陆数据中心网络，未使用任何账号。
测试脚本：`scripts/radio_search.py`。

本记录只覆盖「搜索目录 + 验证流可达」这条链路，以及为它服务的探测方法。
不包含写操作（上报点击、投票、增删电台）。

## 镜像与协议：只有明文 HTTP 可用

`radio-browser.info` 的正确用法是先解析 `all.api.radio-browser.info` 拿到
镜像列表。本机实测这套解析不可用，只能硬编码镜像，且**必须用 http://**。

| 镜像 | https | http |
| --- | --- | --- |
| `all.api.radio-browser.info` | RST | RST |
| `de1.api.radio-browser.info` | 部分端点可用（`/json/stats` 200，`/json/stations/*` RST） | **200，全端点可用** |
| `de2.api.radio-browser.info` | 未测 | **200** |
| `nl1` / `at1` / `fi1` | RST | RST |

HTTPS 的失败形态是 TLS 握手阶段 `Connection reset by peer`，
不是证书问题，也不是 DNS 问题（A/AAAA 都能解析）。
脚本因此固定使用 `http://de1` → `http://de2` 的顺序回退。

## 响应体大小会被中途重置

同一端点在不同 `limit` 下表现完全不同，且失败发生在读响应体的过程中
（`ConnectionResetError: [Errno 104]`），不是建连阶段：

| `countrycode=CN&limit` | 4 次尝试 |
| --- | --- |
| 5 | 3 成功（5533 B） |
| 6 | 2 成功（6676 B） |
| 7、8、9、10、20、50 | 全部失败 |

但并不是纯大小阈值：`/json/languages` 约 32KB 能成功，`/json/countries`
约 13KB 反复失败。更像是按内容特征重置。

**因此脚本每页只取 5 条，靠 `offset` 分页凑够数量。** 实测连续翻 4 页
（offset 0/5/10/15）全部成功，去重后拿到 20 条不重复电台。

## 可用端点

- `GET /json/stations/search?<参数>`
  通用搜索。可用参数：`name`、`countrycode`、`language`、`tag`、
  `order`、`reverse`、`offset`、`limit`、`hidebroken`、
  `bitrateMin`/`bitrateMax`、`codec`、`state`。
  `order` 可用 `clickcount`、`votes`、`name`、`bitrate`、`random` 等。
- `GET /json/stations/topclick/<n>`、`/json/stations/topvote/<n>`
  热门榜。历史上偶发 RST，需重试；`top` 子命令改成用 `search` 加
  `order=clickcount` 实现，稳定性更好。
- `GET /json/stats`
  站点统计（电台总数、broken 数、标签数），响应小、稳定，
  适合做可用性自检。
- `GET /json/servers`、`/json/languages`
  可用但体积大，脚本不依赖。

### 返回字段（实测有的）

`stationuuid`、`name`、`url`、`url_resolved`、`homepage`、`favicon`、
`codec`、`bitrate`、`hls`、`country`、`countrycode`、`state`、
`language`、`tags`、`votes`、`clickcount`、`clicktrend`、
`lastcheckok`、`lastchecktime`、`ssl_error`、`geo_lat`、`geo_long`。

两个坑：

- **`url_resolved` 优先于 `url`。** 前者是目录服务跟随重定向后的最终地址，
  后者常是已失效的入口。
- **`lastcheckok=1` 不可信。** 目录里的检查是低频的，实测 8 条 `lastcheckok=1`
  里至少 2 条当场拉不到（一个 404、一个网络不可达）。所以"列出时验证"必须
  自己探，这也是脚本默认开探测的原因。
- `bitrate` 有脏数据（`2`、`0`），`codec` 常为 `UNKNOWN`。
  脚本对 `<8kbps` 直接不显示。
- `state` 多为旧式威妥玛拼音（`Kwangtung`、`Kwangsi`），中文场景下
  噪声大于信息，脚本只报 `country`。

## 流探测：怎么做才准

探测目标是"能不能真的出声"，不是"URL 是否 200"。

1. **发 GET 读前 4096 字节**，带浏览器 UA 与 `Icy-MetaData: 1`
   （Icecast/Shoutcast 需要后者才不会直接断开）。
2. **判定依据以 `Content-Type` 为主、字节数为辅**：
   - `audio/*`、`application/ogg`、`video/mp2t`、`application/octet-stream`
     → 视为音频
   - 空 body、或 body 以 `<html` / `<!doctype` 开头 → 失败（错误页）
   - body < 256 字节 → 失败（多半已断流）
3. **播放列表要二级验证**：`Content-Type` 含 `mpegurl`、或地址以
   `.m3u8`/`.m3u` 结尾、或 body 以 `#EXTM3U` 开头时，解析出第一个分片，
   再对它发一次 GET。分片拉得到才算可播。
   实测 `ngcdn001.cnr.cn/live/yyzs/index.m3u8` 的播放列表 235 字节，
   分片 `.../232855.ts` 返回 `video/mp2t`。
4. **不要解析音频帧头。** 实测 `.mp3` 流的前几字节经常不是 `0xFF 0xFB`
   帧头（服务器可能从任意位置起播，也可能实际是 AAC），据此判断会误杀。

### 并发与超时预算

ChatBridge 的 `RunTimeout` 是 90 秒，包含模型思考时间，脚本实际只有
约 30 秒窗口。实测 8 路并发探测 12 条流耗时 6.05 秒（受最慢一条拖累）；
搜索 + 探测 6 条整体约 3.2 秒。参数选型：

- 单流超时 5 秒，播放列表分片额外 4 秒
- 探测并发 8
- `--limit` 上限 12

用 `threading`/`ThreadPoolExecutor` 而非串行，串行 12 条最坏要 60 秒。

### 常见失败形态与对应文案

| 现象 | 含义 |
| --- | --- |
| `HTTP 404` | 电台已下线或换了地址 |
| `Connection reset by peer` | 连接被重置（本机对部分境外域名是按域名拦截的） |
| `Network is unreachable` | 该主机不可路由。`stream.zeno.fm` 实测如此，DNS 解析到的是被墙地址 |
| 域名解析失败 | 域名已废弃 |
| 返回网页而非音频 | 该 URL 是介绍页，不是流地址 |

## 与 radio.garden 的关系

用户曾问能否搜 radio.garden 的台。实测本机**不可用**：

- DNS 正常解析（`104.26.13.127`，Cloudflare）
- TCP 能连到 443/80，但 TLS 握手与 HTTP 请求发出后均 `Connection reset by peer`
- 按域名（SNI/Host）拦截，不是 IP 段封锁：`www.cloudflare.com` 200，
  同一 Cloudflare 网段换 `radio.garden` 的 SNI 立即 RST
- 对照组：`somafm.com` 200、`google.com` 000

radio.garden 也没有公开 API（`/api/ara/content/*` 是前端自用的非官方接口），
不适合作为依赖。所以本 skill 用 radio-browser，放弃地理地图式检索。

## 维护提示

- 换镜像时先测 `/json/stats`，再测 `/json/stations/search?limit=5`，
  两步都过才值得写进 `MIRRORS`。
- 如果哪天 HTTPS 恢复，不要急于改成 https：脚本里 http 是经过实测的
  兼容选择，改动前先跑一遍 CN 查询确认。
- 分页大小 `PAGE_SIZE=5` 是踩过 RST 得出的，不要为了"少发几次请求"调大。

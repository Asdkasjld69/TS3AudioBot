---
name: bilibili-search
description: 搜索 B 站（bilibili）内容。当用户说"搜一下 B 站/哔哩哔哩的 XX""找 XX 的视频/UP 主/番剧/直播""B 站最近什么火""B 站排行榜"时触发。只读查询，不登录、不下载、不点赞投币。
---

# B 站搜索

用随附脚本查询 `api.bilibili.com` 的公开接口。脚本自己处理游客 cookie 与
WBI 签名，不依赖第三方包，也不需要账号。

## 工具

```bash
python3 /mystorage/audio/.ts3ab-skills/bilibili-search/scripts/bili_search.py <子命令> [参数]
```

子命令：

```
search <关键词> [--type video|user|live|bangumi|film|all]
                [--page N] [--limit N] [--order ...] [--duration 1-4] [--tids N]
hot  [--limit N]                       # B 站热搜
rank [--rid N] [--limit N]             # 排行榜，rid=0 全站
popular [--limit N]                    # 热门视频
video <BV号|av号|链接>                  # 视频详情
related <BV号|av号|链接> [--limit N]    # 相关推荐
```

`search` 的默认类型是 `video`，默认显示 8 条。`--order` 只对视频有效：
`totalrank`（综合）、`click`（播放最多）、`pubdate`（最新）、`dm`（弹幕最多）、
`stow`（收藏最多）、`duration`（时长最长）。`--duration` 是过滤：
`1` = 10 分钟以下，`2` = 10–30 分钟，`3` = 30–60 分钟，`4` = 60 分钟以上。

## 怎么回答

1. 用户说"搜一下 XX"→ 跑 `search XX --limit 5`，挑最相关的 3–5 条，
   每条给：标题、UP 主、时长/播放量、`https://www.bilibili.com/video/BV...`。
   不要把所有结果都倒出来，也不要贴脚本的原始多行格式。
2. 用户明确说"找 UP 主/番剧/直播"→ 加 `--type user|bangumi|live`。
   用户只说"搜 XX"时先用默认视频，别自作主张换类型。
3. 用户说"最新的/播放最多的"→ 用 `--order pubdate|click`；
   说"长的/短的"→ 用 `--duration 4|1`。
4. 用户问"B 站有什么火的"→ `hot`；"排行榜"→ `rank`；
   "热门视频"→ `popular`。这三个不需要关键词。
5. 用户给出 BV 号或链接问详情 → `video <id>`。想要"类似的" → `related <id>`。
6. 没有结果就如实说"没搜到"，可以建议换关键词或放宽筛选，**不要编造**
   标题、BV 号、播放量。
7. 脚本报错（风控/网络）时原样转述错误，不要说"搜到了"。

搜索结果里的标题带 B 站的高亮标签，脚本已清理；回答时保持清理后的纯文本。
脚本显示的「共 1000+ 条」表示达到了接口返回上限，不是真实总数；
转述时不要说成「一共有 1000 个」。

## 搜到之后要播放

本 skill 只查询，不播放。用户明确说"放第一个/播这个"时才用 `bot-control`：

```bash
ts3ab-ctl play "https://www.bilibili.com/video/BV1xxxxxxxxx"
```

这只是把链接交给 bot 的播放器，和聊天里的 `!play` 等效。用户没要求播放时
不要主动切歌。

## 边界

- 只做 GET 查询：不登录、不评论、不点赞、不投币、不收藏、不关注、不下载。
- 不抓网页 HTML，不走第三方镜像；所有数据来自 `api.bilibili.com`。
- 游客态下部分接口不可用：UP 主空间投稿列表（`/x/space/wbi/arc/search`）
  返回 `-352` 风控，专栏搜索（`search_type=article`）触发 `v_voucher`，
  影视/番剧的播放地址需要会员。遇到这些如实说明，不要绕过。
- 搜索结果最多翻到第 50 页（接口上限 1000 条）；`--limit` 上限 20。
- 不要声称能做的事超出脚本命令：比如"看评论""下载视频""发弹幕"都没有。
- 热搜/排行榜是实时数据，回答时不要加上自己的排名解释或"我认为"。

## 接口与实现

脚本使用的接口、实测状态、WBI 签名细节见同目录 `API-NOTES.md`。
维护脚本时先看那份记录，不要凭记忆改参数。

# Babepedia Enricher for Emby

> 非官方插件，与 babepedia.com 无隶属关系。插件图标使用 babepedia.com 的品牌标识，仅用于说明数据来源。

给 Emby 的欧美演员补全 Babepedia 资料：中文简介、头像、别名，并提供一张可手工纠错的「演员对照表」网页。

## 功能

- **自动补资料**：从 babepedia.com 抓演员资料页，生成中文简介写入 Emby 演员条目；下载头像并作为演员图片写入
- **新片触发**：新入库影片带的新演员隔一段时间自动处理（`AutoOnNewItems`）
- **后台巡检**：每隔 N 分钟补一批尚未处理的演员（`SweepEnabled`），按 `SweepBatch` 控制每轮人数
- **手动识别**：在 Emby 里对演员/影片点「刷新元数据」也能触发（`EnableProvider`）
- **识别时可以直接粘资料页地址**：在识别窗口的名字栏填 `https://www.babepedia.com/babe/Hot_404_Found` 这样的地址，插件会按这一页刮削，并把「演员名 → 地址」自动写进对照表（名字和页面不一致时特别有用，比如 `404Hotfound` → `Hot_404_Found`）
- **对照表网页**：查演员与 babepedia 的对应关系、手工改映射、合并重名、忽略不想处理的演员
- **方形头像与人脸裁剪**：babepedia 的照片多是竖版，下载后按人脸居中裁成正方形再当头像，客户端显示更正常（`SquareAvatar`，默认开启）
- **头像换图**：在对照表页面的头像预览里点一下图，就在 babepedia 的四张照片之间切换，切到哪张就重新裁剪并写回 Emby
- **网址校验**：对照表页面能批量校验「演员 → 资料页」对不对（查无此人、返回搜索结果页、打不开都会标红），结果长期缓存，长任务在服务端后台跑
- **中文翻译**：资料页简介经任意 OpenAI 兼容接口译成简体中文（`TranslateOverview`）

## 环境要求

- Emby Server 4.10（按 `netstandard2.1` + `MediaBrowser.Server.Core 4.10.0.24-beta2` 编译）
- .NET SDK 8（自行构建时需要）
- 一个能访问 babepedia.com 的出口：**机房 IP 基本都会被 Cloudflare 拦**，见下面「封禁与 trawl」

## 安装

1. 从 [Releases](../../releases) 下载最新的 `BabepediaEnricher-vX.Y.Z.zip`
2. 解压到 Emby 的插件目录：
   - Linux：`/var/lib/emby/plugins/`
   - Windows：`%AppData%\Emby-Server\programdata\plugins\`
   - Docker / 群晖：对应容器挂载的 `plugins` 目录
3. 重启 Emby
4. 重启后进入 Emby 控制台 → 插件 → **Babepedia Enricher** → 设置，把下面的配置填好并保存

## 配置

全部配置都在 Emby 的插件设置页里：**控制台 → 插件 → Babepedia Enricher → 设置**。保存后立即生效，不需要重启 Emby。

设置存在 Emby 插件配置目录下的 `Babepedia Enricher.json`（Linux 一般是 `plugins/configurations/Babepedia Enricher.json`，Windows 在 `%AppData%\Emby-Server\programdata\plugins\configurations\`），插件使用的日志、对照表等文件也都放在同一个目录，路径随 Emby 的安装位置自动推导，不用手改。

| 设置项 | 默认 | 说明 |
|---|---|---|
| 媒体库 ID | 空 | 只处理这个媒体库的影片；留空＝所有媒体库。要限定的话，在 Emby 里打开该媒体库，复制地址栏 `id=` 后面的值 |
| Emby API Key | 空 | 控制台 → API 密钥里新建。写头像必须填 |
| 代理地址 | 空 | 抓 babepedia 用的正向代理，见「封禁与 trawl」。留空＝直连 |
| 代理超时（秒） | `120` | 走代理时单次请求超时；首次过 Cloudflare 挑战要约 15 秒 |
| Emby 本机地址 | `http://127.0.0.1:8096` | 插件自己往 Emby 写头像用 |
| 公网访问地址 | 空 | 给客户端显示图片用的地址前缀，见「图片地址的坑」 |
| 新片自动补全 | `true` | 新入库影片自动处理 |
| 新片延迟（秒） | `90` | 新片入库后等多久再处理，等 Emby 先刮出演员 |
| 覆盖已有信息 | `false` | 开启＝连已有头像和简介也替换；关闭＝只补缺口 |
| 只处理女演员 | `true` | 关闭则男女演员都尝试匹配 |
| 后台巡检 | `true` | 后台批量补未处理的演员 |
| 巡检间隔（分钟） | `30` | 对外网抓取建议 30，太快容易被封 |
| 每轮处理人数 | `4` | 建议 4，请求越少越安全 |
| 自动合并重名 | `true` | 同名且指向同一资料页的演员自动合并 |
| 允许手动识别调用 | `true` | Emby 里「识别 / 刷新元数据」时也调用本插件 |
| 翻译简介为中文 | `true` | 需要填下面的翻译接口 |
| 翻译接口地址 | 空 | 任意 OpenAI 兼容接口的 `/v1` 地址；留空不翻译 |
| 翻译接口密钥 | 空 | 接口密钥 |
| 翻译模型 | 空 | 模型名，例如 `gpt-4o-mini` |
| 对照表文件路径 | 空 | 留空＝插件配置目录下的 `babepedia-overrides.json`（推荐留空） |
| 每次运行上限 | `0` | 单次运行最多处理几名演员，0＝不限 |
| 裁成方形头像 | `true` | babepedia 的图多是竖版，开启后裁成正方形再写头像，脸更大更居中 |
| 人脸检测服务地址 | 空 | 可选。填了就能按人脸居中裁剪，例如 `http://127.0.0.1:8790`；留空自动探测本机 8790，探测不到就用下面的固定规则裁剪 |
| 裁剪缩放 | `0.78` | 0.5–1.0。1.0＝取满画面宽度；越小脸越大（人脸裁剪生效时此项只作回退） |
| 裁剪顶部留白 | `0.02` | 0–0.4，从画面顶部让出多少再裁，防止切到头发 |
| 头像输出边长 | `512` | 128–1024，裁好后缩放到这个像素边长 |
| 只匹配不写入 | `false` | 先看会怎么改，不真正写库 |
| 调试日志 | `false` | 写 `babepedia-debug.log` |

> 从 1.0.0.41 及更早版本升级：以前是手改 `plugins/configurations/babepedia-enricher.json`，现在改成在设置页里填。升级后请把旧文件里的值照抄到设置页，旧文件不再读取（可以留作备份）。

## 对照表网页

插件内置一个小型 HTTP 服务，监听 **18083** 端口（绑定所有网卡），访问 `/map` 查看对照表。必须带令牌：

```
http://<你的服务器>:18083/map?t=<令牌>
```

令牌在第一次启动时自动生成，位于 `plugins/configurations/babepedia-admin-token.txt`。不带令牌访问 `/` 会返回 403，这是有意的。

页面上能做的事：

- **看对照**：演员名 → babepedia 资料页（slug）、校验结果、中文简介
- **改映射**：给某个演员手工指定 babepedia 地址或 slug，保存后立即生效；已保存的条目默认上锁，点「修改」才可编辑，防止误删误剪
- **搜索**：按名字或网址即时过滤，几百条也能马上找到要改的那一条
- **保存即校验**：保存后，改动过或新填的网址会立刻校验一次，结果直接出现在「校验」栏
- **校验全部网址**：后台逐个打开全部资料页，通过的结果长期缓存（只查新增和改过的）；另有「强制重校」忽略缓存重查
- **只看失败**：校验跑完自动只显示红色行，修好一行它就消失、按钮上的数字跟着减少，改完再点一次恢复全部
- **重新抓取**：对单个演员立即重抓一次（不用等巡检）
- **重裁全部头像**：按当前裁剪设置把对照表里已填网址的演员头像全部重做一遍（先查本地缓存，没有才下载），在服务端后台跑，手机可以锁屏
- **演员头像预览**：底部可折叠板块，一行一个「名字 + 头像」，点图在 babepedia 的四张照片之间切换并写回 Emby（只列对照表里已填网址的演员）
- **还没补到资料的演员**：列出这个库里缺头像或简介、且还没处理到的演员，可以填、可以忽略
- **还没有 babepedia 页面的演员**：列出库里出现过、但没采到资料页的演员。确认某人 babepedia 上确实没有页面，就在这一行点「无此页」（或者在对照表里删掉他的条目），他不会再出现在这份名单里，也不会被「一键补全网址」按名字编出一个错网址；点错了可以用上面的「放回名单」恢复
- **一键补全网址**：按 `https://www.babepedia.com/babe/名字_下划线` 的规律生成网址填进对照表（橙色底，先不写入），再逐条核对页面名字，通过显示官网名、失败标红，你核对完点保存才生效
- **合并重名 / 忽略**：同名同页的重复演员可一键合并；不想处理的演员丢进忽略名单，不再尝试
- **自动回填**：演员名和 babepedia 页面名字一致时（忽略大小写、空格、下划线、标点），插件会自动把它写进对照表，不用手工一条条填。库里已经刮过的演员按记录一次性补齐，新演员抓到资料页后也会顺手补上；这两步都不额外发请求

页面在手机上也能用：窄屏时每条记录改成上下排列，按钮不会出框。重裁、校验这类长任务都在服务端跑，网页只是显示进度，锁屏、切 App、关掉网页都不影响。

网页文件随插件一起发布：启动时如果配置目录里没有 `babepedia-admin.html`、或者版本比插件自带的旧，就自动写入并在升级前备份一份；你自己改过的页面不会被覆盖。

接口就是页面背后的那些（`/api/state`、`/api/save`、`/api/apply`、`/api/verify`、`/api/verifyall`、`/api/verifystatus`、`/api/verifyresults`、`/api/recrop`、`/api/recropstatus`、`/api/nopage`、`/api/nopage-dismiss`、`/api/nopage-restore`、`/api/actors`、`/api/photo`、`/api/drop`、`/api/refetch`、`/api/dupes`、`/api/merge-dupes`、`/api/ignore`、`/api/unignore`），都要带令牌，不需要开放公网——用 SSH 隧道或内网访问更安全：

```bash
ssh -L 18083:127.0.0.1:18083 用户名@服务器
# 然后本机浏览器打开 http://127.0.0.1:18083/map?t=<令牌>
```

### 人脸检测服务（可选，想让头像「以脸为中心」才需要）

方形头像默认走**固定规则**裁剪（取画面中间偏上的一块），不需要任何额外服务。
想要「以脸为中心」的效果，需要另外一个很小的人脸检测服务——它**不在插件里**，要单独部署，源码就在本仓库的 [`face-service/`](./face-service) 目录（Python + OpenCV 调 YuNet 模型，模型文件也在里面）。

插件只负责调用它，所以换模型、升级运行时、重建容器都不影响插件发布。

**部署**（在装 Emby 的那台机器上，仓库根目录里执行）：

```bash
cd face-service
docker compose up -d --build          # 首次构建几分钟
curl -s http://127.0.0.1:8790/health  # 期望 {"ok":true}
```

容器名 `babepedia-face`，`restart: unless-stopped`（开机自启），端口**只绑 `127.0.0.1:8790`**，不对外暴露；实测镜像约 361 MB、常驻内存约 186 MiB、不需要 GPU。

**在插件里启用**：Emby 控制台 → 插件 → Babepedia Enricher → 设置 → 「人脸检测服务地址」填 `http://127.0.0.1:8790`（留空也会自动探测本机 8790，效果一样）。保存立即生效，不用重启 Emby。

如果 Emby 自己跑在容器里，`127.0.0.1` 指的是 Emby 容器内部，要填容器网络里能到达的地址，并把 compose 里 `127.0.0.1:8790:8790` 改成你需要的绑定方式。

**怎么确认在用人脸裁**（Emby 日志里插件输出的行）：

- 启动时：`人脸检测服务已连接: http://127.0.0.1:8790`，或 `人脸检测服务未启用，按固定规则裁剪`
- 每批巡检结束：`本次头像裁剪: 人脸 N 张 / 固定规则 M 张`
- 服务挂了的那一批：`人脸检测服务无响应，这批头像按固定规则裁剪: …`
- 手动「重裁全部头像」：进度里直接写 `（人脸 A / 规则 B，缓存 C / 下载 D）`
- 想看每一张演员走的是哪条路：打开「调试日志」，会多出 `头像裁剪方式: 人脸（演员名）`

服务停着或没部署都不影响补资料：插件按固定规则裁剪，并且最多 30 秒后自动重新连上，不需要重启 Emby。
更细的部署说明、常见问题、接口与模型许可见 [`face-service/README.md`](./face-service/README.md)。

### 图片地址的坑（很关键）

拿到头像后，插件要给出一个 URL 让客户端去取图。这里有两个地址必须分开：

- `EmbyBaseUrl`（默认 `http://127.0.0.1:8096`）：**插件自己**下载/上传图片时用
- `PublicBaseUrl`：**客户端**取图时用。如果你的 Emby 是通过 `https://emby.example.com` 访问的，这里必须填这个 https 域名，否则：

  - 手机/浏览器访问 https 页面时，图片是 http 或 127.0.0.1，会被当混合内容直接拦掉
  - 用 127.0.0.1 更糟，那是**客户端自己的手机**，根本没这个服务

所以填了 `PublicBaseUrl` 之后，插件给客户端的 URL 用域名，自己发请求时再把域名换回 `EmbyBaseUrl`。

## 封禁与 trawl

### 为什么会封

babepedia 前面是 Cloudflare。实测：

- **机房 IP 直连**：经常直接返回 `Error 1020 Access denied`（整站 403），这是 IP 级硬封，换 UA、换浏览器都没用
- **频繁请求**：早期配置每 90 秒抓 20 个演员、失败不缓存，累计刷出 1.6 万次 403，IP 就被拉黑了
- **挑战页**：有些 IP 拿到的是 `Just a moment...`（JS 挑战）而不是 1020，这种用能执行 JS 的浏览器还有机会

结论：**机房 IP 不适合直连**，要么走住宅/家宽出口，要么用能过挑战的浏览器代理。

### trawl 是什么

[trawl](https://github.com/germondai/trawl) 是基于 Camoufox（改造过的 Firefox，自带指纹伪装）的抓取代理，兼容 FlareSolverr 的 `/v1` 接口，还带一个 MITM 正向代理端口。实测同一台机器：

- FlareSolverr（Chromium）：2 秒内被判 `blocked`
- trawl（Camoufox）：第一次 15 秒左右过挑战拿到真页面，之后有会话/缓存，0.2 秒

部署大致这样（在能出网的机器上）：

```bash
docker run -d --name trawl \
  -p 8191:8191 -p 8192:8192 \
  -e MITM_ENABLED=true \
  -e MITM_CA_DIR=/data/proxy-ca \
  -e BROWSER_POOL_SIZE=1 \
  -v trawl_proxy_ca:/data/proxy-ca \
  --restart unless-stopped \
  ghcr.io/germondai/trawl:latest
```

- `8191`：API（FlareSolverr 兼容 `/v1`，也能下 CA）
- `8192`：challenge-aware 正向代理，插件就是填这个地址到 `ProxyUrl`，例如 `http://<代理机>:8192`

### 用 trawl 代理要做的两件事

**1）装 CA**：8192 是 MITM 代理，HTTPS 会被它自签的 CA 重签，客户端必须信任这个 CA，否则报证书错误。

```bash
curl -o /usr/local/share/ca-certificates/trawl-ca.crt http://<代理机>:8191/proxy-ca.crt
update-ca-certificates
```

注意：如果机器上装了非系统自带的 openssl（比如 LibreSSL），`update-ca-certificates` 可能静默失败（只建链接不重建 bundle）。用系统 openssl 重跑：

```bash
PATH=/usr/bin:/bin:/usr/sbin:/sbin update-ca-certificates --fresh
```

Python 的 `requests` 默认用 certifi 而不是系统库，脚本里要显式 `verify="/etc/ssl/certs/ca-certificates.crt"`。

**2）别忘了端口收敛**：8191/8192 是通用代理，谁都能拿来用。只放行你自己的服务器：

```bash
ufw allow from <你的服务器IP> to any port 8191 proto tcp
ufw allow from <你的服务器IP> to any port 8192 proto tcp
```

Docker 发布的端口走的是 FORWARD 链，**光改 UFW 不管用**，还要在 `DOCKER-USER` 链上限制，否则公网照样能连。

### 代码里已经处理的两个坑

- **代理返回 gzip**：走 trawl 时响应带 `Content-Encoding: gzip`，不解压会把压缩字节当 HTML 解析，解析全失败。客户端已开自动解压
- **本机地址不能走代理**：写头像时要访问 Emby 自己的 `127.0.0.1:8096`，如果也丢给代理，代理机上的 127.0.0.1 是它自己，必然 502。代码对 127.0.0.1 / localhost / ::1 做了强制直连

## 请求节奏（重要）

babepedia 对抓取很敏感，默认值是按「别被封」调的：

- 两次请求强制间隔 ≥1.2 秒
- 连续 3 次 403/429 就冷却 10 分钟，期间不发请求
- 资料页不存在的演员（404 或跑到「Results for xxx」结果页）**24 小时内不再重试**，避免反复撞墙
- 巡检间隔 30 分钟、每轮 4 人；早期 5 分钟/8 人的配置容易把 IP 刷进黑名单
- **已经补全过的演员不再重复抓取**：头像和中文简介都有了、且条目里记录的 babepedia 资料页与对照表里的一致，巡检时直接跳过，一个请求都不发。只有这三种情况才抓：新演员第一次处理、资料缺头像或简介、对照表里改了它的映射
- 对照表里的「重新抓取」仍然可以强制单个演员重抓

请求量参考：演员都补全之后，稳态巡检基本是 0 请求；有新演员待补时按每轮最多 4 人算，约 8 次/小时。早期那种 5 分钟/8 人、且每轮把映射表重抓一遍的跑法是 370 次/小时，最容易撞封禁。

## 方形头像裁剪

`裁成方形头像` 打开时（默认开），插件在写头像前把图裁成正方形：边长取 `min(宽,高) × 裁剪缩放`，水平居中，从顶部 `裁剪顶部留白` 处开始裁，再缩放到 `头像输出边长` 并把角色写进 Emby。babepedia 顶部那四张图基本是头肩/半身竖构图，实测这套参数头部完整、脸占画面约三分之一。

- 想更突出脸：把 `裁剪缩放` 调到 0.6–0.7；想多留点身体：调到 0.9–1.0
- 裁剪用的是纯托管的 ImageSharp（内嵌在插件 DLL 里，不额外放文件）；解码失败时**保留原图**，不会因为裁剪把头像弄丢
- 手动在「远程图片」里挑的那一张，落盘前也走同一套裁剪

已经入库的演员要重裁，用对照表令牌调这个接口（后台跑，进度看日志）：

```bash
# 先干跑，只统计不动手
curl "http://127.0.0.1:18083/api/recrop?t=<令牌>&dry=1"
# 确认后真跑，先拿 20 个试
curl "http://127.0.0.1:18083/api/recrop?t=<令牌>&limit=20"
# 全量
curl "http://127.0.0.1:18083/api/recrop?t=<令牌>"
```

接口立刻返回 `{"ok":true,"started":true}`，实际在后台按每 300 毫秒一个的节奏重下头像并覆盖，避免把 babepedia 惹毛；结果写进 Emby 日志（`重裁头像：扫描 N，处理 M，成功 …`）。

## 已知限制

- 只处理演员（人物）元数据，不动影片本身的标题/简介（那是 TPDB / StashDB 的活）
- babepedia 没有的演员，抓多少次都没有；进对照表点「忽略」比让它反复重试更好
- 资料页结构变了会导致解析失败，改对应解析规则即可，不影响其他演员

## 构建

```bash
dotnet build -c Release
```

产物：`bin/Release/netstandard2.1/BabepediaEnricher.dll`。用 Docker：

```bash
docker run --rm -v "$PWD":/src -w /src mcr.microsoft.com/dotnet/sdk:8.0 dotnet build -c Release
```

## 隐私

- 只把演员名字发到 babepedia 做查询；如果开了翻译，翻译请求只包含资料页的简介文本
- 对照表网页监听 18083 端口、绑定所有网卡，靠 `?t=令牌` 鉴权，没有令牌一律 403。**端口本身没有 TLS、也没有账号体系**，所以请用防火墙限制来源（只放行本机或内网），或者干脆只通过 SSH 隧道访问；不要直接把它暴露到公网
- API Key、令牌都存在本机 `plugins/configurations/` 下，不写日志

## 许可

MIT，见 [LICENSE](LICENSE)。

第三方组件：方形头像裁剪使用 [SixLabors.ImageSharp](https://github.com/SixLabors/ImageSharp) 2.1.x（Apache-2.0），以嵌入资源形式打包，不做任何修改。

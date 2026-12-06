# Babepedia Enricher for Emby

给 Emby 的欧美演员补全 Babepedia 资料：中文简介、头像、别名，并提供一张可手工纠错的「演员对照表」网页。

## 功能

- **自动补资料**：从 babepedia.com 抓演员资料页，生成中文简介写入 Emby 演员条目；下载头像并作为演员图片写入
- **新片触发**：新入库影片带的新演员隔一段时间自动处理（`AutoOnNewItems`）
- **后台巡检**：每隔 N 分钟补一批尚未处理的演员（`SweepEnabled`），按 `SweepBatch` 控制每轮人数
- **手动识别**：在 Emby 里对演员/影片点「刷新元数据」也能触发（`EnableProvider`）
- **对照表网页**：查演员与 babepedia 的对应关系、手工改映射、合并重名、忽略不想处理的演员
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
4. 打开 `plugins/configurations/babepedia-enricher.json` 填好配置（见下），改完下一轮巡检生效，不必重启

## 配置

配置来源有两层，后者覆盖前者：

1. 代码里的默认值（都是安全值：不指定媒体库、不翻译、不走代理）
2. `plugins/configurations/babepedia-enricher.json`（手写覆盖，热加载）

| 键 | 默认 | 说明 |
|---|---|---|
| `LibraryId` | 空 | 只处理这个媒体库的影片；留空＝处理所有媒体库 |
| `AutoOnNewItems` | `true` | 新入库影片自动处理 |
| `AutoDelaySeconds` | `90` | 新片入库后等多久再处理 |
| `OverwriteExisting` | `true` | 已有人物资料时是否覆盖 |
| `EnableProvider` | `true` | 允许 Emby 刷新元数据时调用本插件 |
| `SweepEnabled` | `true` | 后台巡检开关 |
| `SweepIntervalMinutes` | `5` | 巡检间隔（分钟），对外网抓取建议 30 |
| `SweepBatch` | `8` | 每轮最多处理几人，建议 4 |
| `MaxPerRun` | `0` | 单次运行处理上限，0＝不限 |
| `AutoMergeDupes` | `true` | 巡检时自动合并同名且指向同一资料页的重复演员 |
| `TranslateOverview` | `true` | 把简介译成简体中文 |
| `OpenAIBaseUrl` | 空 | 任意 OpenAI 兼容接口的 `/v1` 地址；留空不翻译 |
| `OpenAIApiKey` | 空 | 接口密钥 |
| `OpenAIModel` | 空 | 模型名 |
| `EmbyBaseUrl` | `http://127.0.0.1:8096` | 插件往 Emby 写头像用的本机地址 |
| `PublicBaseUrl` | 空 | 给客户端显示图片用的地址前缀，见下面「图片地址的坑」 |
| `EmbyApiKey` | 空 | Emby 管理员 API Key，写头像要用 |
| `NgiConfigPath` | 空 | 可选：ngi 的 `config.json` 绝对路径。填了才会在 `EmbyApiKey` 为空时去里面取 Key，留空不尝试 |
| `ProxyUrl` | 空 | 抓 babepedia 用的正向代理，见「封禁与 trawl」 |
| `ProxyTimeoutSeconds` | `30` | 走代理时单次请求超时，首次过 Cloudflare 挑战要 15 秒左右，建议 ≥120 |
| `OverridesPath` | `plugins/configurations/babepedia-overrides.json` | 人工映射表路径 |
| `DryRun` | `false` | 只匹配不写入，用来先看效果 |
| `DebugLog` | `false` | 写调试日志 |

## 对照表网页

插件内置一个小型 HTTP 服务，监听 **18083** 端口（绑定所有网卡），访问 `/map` 查看对照表。必须带令牌：

```
http://<你的服务器>:18083/map?t=<令牌>
```

令牌在第一次启动时自动生成，位于 `plugins/configurations/babepedia-admin-token.txt`。不带令牌访问 `/` 会返回 403，这是有意的。

页面上能做的事：

- **看对照**：演员名 → babepedia 资料页（slug）、是否命中、资料是否已写入、中文简介
- **改映射**：给某个演员手工指定 babepedia 地址或 slug，保存后下次巡检按它走
- **重新抓取**：对单个演员立即重抓一次（不用等巡检）
- **合并重名**：列出同名同页的重复演员，可一键合并
- **忽略 / 取消忽略**：不想处理的演员丢进忽略名单，不再尝试

接口就用页面背后的那几个（`/api/state`、`/api/save`、`/api/apply`、`/api/verify`、`/api/refetch`、`/api/dupes`、`/api/merge-dupes`、`/api/auto-merge`、`/api/ignore`、`/api/unignore`），都是 POST + 令牌，不需要开放公网——用 SSH 隧道或内网访问更安全：

```bash
ssh -L 18083:127.0.0.1:18083 用户名@服务器
# 然后本机浏览器打开 http://127.0.0.1:18083/map?t=<令牌>
```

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

请求量参考：按 30 分钟/4 人跑，约 51 次/小时；按 5 分钟/8 人是 370 次/小时，后者有封禁风险。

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

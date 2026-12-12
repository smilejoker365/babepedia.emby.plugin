# babepedia-face

Babepedia Enricher 用来「找脸在哪」的小服务，**独立部署**，不打包进插件。

插件本身不需要它也能用：没有这个服务时按固定规则裁剪头像；有它时以人脸为中心裁，脸更大更居中。

- 只做检测（脸在哪、多大、五官在哪），**不识别身份**，不联网，不上传任何图片
- 返回 5 个五官点（双眼、鼻尖、两个嘴角），插件用它按眼距取景，所有人头像的脸大小才统一
- 两个尺度各检一遍（长边 1000 与 640）互相印证：只在单一尺度出现的框会被扣分，手臂/手肘那种假框基本进不来；两遍都找不到再按 3×3 分块补检小脸
- 只监听本机回环，插件在同一台机器上通过 `http://127.0.0.1:8790` 调用

## 需要什么

- Docker 20.10+ 与 docker compose v2（`docker compose` 命令）
- 一个能构建镜像的机器（就是跑 Emby 的那台，或者任何能连到 Emby 的机器）
- 资源占用实测：镜像约 380 MB，CPU 基本为 0（只在上一次检测的一瞬间用一下）
- 容器在 compose 里限了 `cpus: 2.0`：重裁整批时最多吃掉两个核，不影响 Emby 播放和转码
- 不需要 GPU，CPU 就能跑到毫秒级

## 部署（三步）

在仓库根目录下（`face-service/` 是随仓库一起发布的）：

```bash
cd face-service

# 1. 构建并启动（首次会拉 python 镜像和 opencv 依赖，几分钟）
docker compose up -d --build

# 2. 确认服务活着
curl -s http://127.0.0.1:8790/health      # 期望 {"ok":true}
curl -s http://127.0.0.1:8790/version     # 期望 {"model":"yunet-2023mar-kps","score":0.6,"multi_scale":true}

# 3. 用一张真图试一次检测（换成你任意一张 jpg/png）
curl -s --data-binary @/path/to/photo.jpg http://127.0.0.1:8790/detect
# 期望类似 {"found":true,"x":621.0,"y":219.0,"w":226.0,"h":338.0,"score":0.93,
#            "landmarks":[690,290,782,292,738,340,700,392,780,394],
#            "image_w":1440,"image_h":1798,"model":"yunet-2023mar-kps","passes":2,"agreed":true}
```

`docker compose` 里已经写好：容器名 `babepedia-face`、`restart: unless-stopped`（开机自启）、
端口只绑 `127.0.0.1:8790`（不对外暴露）、自带 healthcheck。

## 在插件里启用

Emby 控制台 → 插件 → **Babepedia Enricher** → 设置 → 「人脸检测服务地址」：

- 服务就在**同一台机器**上：填 `http://127.0.0.1:8790`（留空也会自动探测本机 8790，效果一样）
- 服务在**另一台机器**或另一个容器：填插件能访问到的地址，例如 `http://10.0.0.5:8790`；
  这种情况下要把 compose 里的 `127.0.0.1:8790:8790` 改成 `8790:8790` 或 `内网IP:8790:8790`，
  并确保只对你自己的网络开放

保存后立即生效，**不需要重启 Emby**；插件每次裁头像都会重新判断一次服务在不在。

## 怎么确认真的在用人脸裁

看 Emby 日志里插件输出的这几行：

- 启动时：`人脸检测服务已连接: http://127.0.0.1:8790`，或没探测到时 `人脸检测服务未启用，按固定规则裁剪`
- 每批巡检结束：`本次头像裁剪: 人脸 N 张 / 固定规则 M 张`
- 服务挂了时，那一批会有一句：`人脸检测服务无响应，这批头像按固定规则裁剪: …`
- 手动「重裁全部头像」：进度里直接写 `（人脸 A / 规则 B，缓存 C / 下载 D）`

想看每一张演员具体走的是哪条路，把插件设置里的「调试日志」打开，会多出
`头像裁剪方式: 人脸（演员名）` / `头像裁剪方式: 固定规则（演员名）`。

## 常用操作

```bash
docker compose logs -f --tail=100     # 看日志
docker compose restart                # 重启（插件会在下一次裁剪 / 30 秒内自动接回）
docker compose down                   # 停掉并删除容器（插件自动回退固定规则）
docker compose up -d --build          # 改了代码后重建
```

想换模型：把模型文件放进 `models/`，用环境变量指过去（compose 里加 `FACE_MODEL: "/app/你的模型.onnx"`，
并把 Dockerfile 的 `COPY models/...` 换掉）。当前只支持 OpenCV 的 `FaceDetectorYN` 能读的 YuNet 系列。

## 接口

- `GET /health` → `{"ok":true}`
- `GET /version` → `{"model":"yunet-2023mar","score":0.6}`
- `POST /detect`，请求体是图片二进制（jpg/png），返回**面积最大的那张脸**：

  ```json
  {"found":true,"x":621.0,"y":219.0,"w":226.0,"h":338.0,"score":0.93,"image_w":1440,"image_h":1798}
  ```

  `x/y/w/h` 是像素坐标；没检测到脸时返回 `{"found":false}`，插件就回退固定规则。

环境变量：`FACE_PORT`（默认 8790）、`FACE_SCORE`（置信度阈值，默认 0.6）、`FACE_MODEL`（模型路径）。

## 模型与许可

- 模型：[YuNet](https://github.com/opencv/opencv_zoo/tree/main/models/face_detection_yunet) `2023mar`（OpenCV Zoo 官方发布的轻量人脸检测模型，约 230 KB），文件是 `models/yunet.onnx`，sha256 `8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4`
- 许可：MIT，版权归 Shiqi Yu，见 [LICENSE-YuNet](./LICENSE-YuNet)。只做检测、不做人脸识别
- 论文：Wu et al., *Yunet: A tiny millisecond-level face detector*, Machine Intelligence Research, 2023

## 常见问题

**`/health` 连不上**

- `docker compose ps` 看容器是不是 Up / healthy；`docker compose logs --tail=50` 看报错
- 8790 被占用：改 compose 里的端口映射，并同步改插件设置里的地址
- 在 arm64（比如树莓派、部分 NAS）上构建失败：`opencv-python-headless` 需要对应架构的 wheel，换 `python:3.11-slim` 的对应架构镜像重试

**插件日志一直说「未启用」或「无响应」**

- 先在本机 `curl http://127.0.0.1:8790/health` 确认服务本身没问题
- Emby 如果自己跑在容器里，`127.0.0.1` 指的是 **Emby 容器内部**，要用容器网络里能到达的地址（比如 compose 同一网络的 `http://babepedia-face:8790`）
- 服务刚重启：插件最多 30 秒后自动接回，不用动 Emby

**占了内存会不会影响 Emby**

实测常驻约 186 MiB，CPU 空闲时接近 0；模型很小，没有 GPU 也能用。

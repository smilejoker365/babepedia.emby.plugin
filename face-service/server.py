"""Babepedia 头像人脸检测服务（独立于 Emby 插件）。

POST /detect  body = 图片二进制（jpg/png）
  -> {"found":true,"x":..,"y":..,"w":..,"h":..,"score":..,
      "landmarks":[rx,ry,lx,ly,nx,ny,mrx,mry,mlx,mly],
      "image_w":..,"image_h":..,"model":"yunet-2023mar-kps","passes":N}
GET  /health  -> {"ok":true}
GET  /version -> {"model":"yunet-2023mar-kps","score":..,"multi_scale":true}

模型是 OpenCV Zoo 的 YuNet（MIT）。这里做三件 OpenCV 自带接口没做的事：
1. 把那 5 个五官关键点一起返回——插件用它按眼距取景，人脸大小才统一；
2. 多尺度补检：整图检不到或分数偏低时，再切 2×2 带重叠的小块各检一遍，
   小脸（全身照里的那种）就不会因为分辨率不够被漏掉；
3. 几何合理性过滤：眼睛距离、鼻嘴上下关系不对的框直接丢掉，
   手肘/手臂那种假框基本进不来。
"""
import ctypes
import json
import os
import sys
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import cv2
import numpy as np

MODEL = os.environ.get("FACE_MODEL", "/app/yunet.onnx")
PORT = int(os.environ.get("FACE_PORT", "8790"))
SCORE = float(os.environ.get("FACE_SCORE", "0.6"))
MODEL_TAG = "yunet-2023mar-kps"

_detector = cv2.FaceDetectorYN.create(MODEL, "", (320, 320), SCORE, 0.3, 5000)
_lock = threading.Lock()

try:
    _libc = ctypes.CDLL("libc.so.6")
except Exception:  # 非 glibc 环境就跳过
    _libc = None


def _trim_memory():
    """把解码大图后不还给系统的内存还给系统（Opencv/numpy 会留一堆 arena）。"""
    if _libc is None:
        return
    try:
        _libc.malloc_trim(0)
    except Exception:
        pass


def _run(img, score):
    h, w = img.shape[:2]
    with _lock:
        _detector.setScoreThreshold(score)
        _detector.setInputSize((w, h))
        _, faces = _detector.detect(img)
    if faces is None:
        return []
    out = []
    for f in faces:
        box = [float(f[0]), float(f[1]), float(f[2]), float(f[3])]
        kps = [float(x) for x in f[4:14]]
        out.append({"box": box, "kps": kps, "score": float(f[-1])})
    return out


def _iou(a, b):
    ax2, ay2 = a[0] + a[2], a[1] + a[3]
    bx2, by2 = b[0] + b[2], b[1] + b[3]
    ix = max(0.0, min(ax2, bx2) - max(a[0], b[0]))
    iy = max(0.0, min(ay2, by2) - max(a[1], b[1]))
    inter = ix * iy
    if inter <= 0:
        return 0.0
    union = a[2] * a[3] + b[2] * b[3] - inter
    return inter / union if union > 0 else 0.0


def _sane(box, kps):
    """五官几何自检：眼距和鼻嘴上下关系不对的，当假框丢掉。"""
    w, h = box[2], box[3]
    if w <= 4 or h <= 4:
        return False
    rx, ry, lx, ly = kps[0], kps[1], kps[2], kps[3]
    nx, ny = kps[4], kps[5]
    mrx, mry, mlx, mly = kps[6], kps[7], kps[8], kps[9]
    eye = ((lx - rx) ** 2 + (ly - ry) ** 2) ** 0.5
    eye_y = (ry + ly) / 2.0
    mouth_y = (mry + mly) / 2.0
    # 眼距占脸宽的比例：正脸约 0.45，侧脸会小一些；0.18 以下基本是误检
    if eye < w * 0.18 or eye > w * 0.95:
        return False
    # 鼻子在眉眼和嘴角之间、嘴角在鼻子下方，顺序不对说明框里不是一张正着的脸
    if mouth_y <= eye_y:
        return False
    if not (eye_y - h * 0.10 <= ny <= mouth_y + h * 0.10):
        return False
    aspect = w / h
    if aspect < 0.4 or aspect > 2.0:
        return False
    return True


def _tiles(w, h):
    """3×3 带 12% 重叠的小块：两个尺度都找不到脸时，最后再分块试一次。"""
    ox, oy = int(w * 0.12), int(h * 0.12)
    step_x, step_y = w // 3, h // 3
    xs = [(max(0, i * step_x - ox), min(w, (i + 1) * step_x + ox)) for i in range(3)]
    ys = [(max(0, i * step_y - oy), min(h, (i + 1) * step_y + oy)) for i in range(3)]
    for x0, x1 in xs:
        for y0, y1 in ys:
            if x1 - x0 >= 96 and y1 - y0 >= 96:
                yield x0, y0, x1, y1


def _resized(img, target_long):
    """把图缩到长边 ≤ target_long，返回 (图, 反算系数)。"""
    h, w = img.shape[:2]
    long_edge = max(w, h)
    if long_edge <= target_long:
        return img, 1.0
    k = target_long / float(long_edge)
    small = cv2.resize(img, (max(1, int(w * k)), max(1, int(h * k))), interpolation=cv2.INTER_AREA)
    return small, 1.0 / k


def _candidates(img, score):
    """在给定图上跑一次检测，返回原图坐标的候选（含五官点）。"""
    faces = _run(img, score)
    out = []
    if not faces:
        return out
    h, w = img.shape[:2]
    for f in faces:
        b = [f["box"][0], f["box"][1], f["box"][2], f["box"][3]]
        kps = list(f["kps"])
        out.append({"box": b, "kps": kps, "score": f["score"]})
    return out


def _scale_back(cands, k):
    for c in cands:
        b = c["box"]
        c["box"] = [b[0] * k, b[1] * k, b[2] * k, b[3] * k]
        kps = c["kps"]
        c["kps"] = [v * k for v in kps]
    return cands


def _shift(cands, dx, dy):
    for c in cands:
        b = c["box"]
        c["box"] = [b[0] + dx, b[1] + dy, b[2], b[3]]
        k = c["kps"]
        c["kps"] = [k[i] + dx if i % 2 == 0 else k[i] + dy for i in range(10)]
    return cands


def detect(img_bytes):
    arr = np.frombuffer(img_bytes, np.uint8)
    img = cv2.imdecode(arr, cv2.IMREAD_COLOR)
    if img is None:
        return {"found": False, "error": "decode_failed"}

    h, w = img.shape[:2]
    passes = 0

    # 两个尺度各跑一次：大图容易把手臂/手肘当成脸，小图容易漏小脸。
    # 两个尺度都认出来的框最可信，只在一个尺度出现的会被扣分。
    groups = []
    for target in (1000, 640):
        sub, k = _resized(img, target)
        passes += 1
        got = _scale_back(_candidates(sub, SCORE), k)
        got = [c for c in got if _sane(c["box"], c["kps"])]
        groups.append(got)

    def _agree(c, other):
        return any(_iou(c["box"], o["box"]) > 0.35 for o in other)

    scored = []
    for i, group in enumerate(groups):
        other = groups[1 - i]
        for c in group:
            weight = 1.0 if _agree(c, other) else 0.75
            scored.append((c, weight))

    if not scored:
        # 两遍都没脸，再按 3×3 分块补一次（全身照里那种很小的脸）
        for x0, y0, x1, y1 in _tiles(w, h):
            crop = img[y0:y1, x0:x1]
            if crop.size == 0:
                continue
            passes += 1
            got = _shift([c for c in _scale_back(_candidates(crop, SCORE), 1.0)
                          if _sane(c["box"], c["kps"])], x0, y0)
            for c in got:
                scored.append((c, 0.6))

    if not scored:
        return {"found": False, "image_w": int(w), "image_h": int(h),
                "model": MODEL_TAG, "passes": passes}

    # 去重后按「可信度 × 分数、再按脸大小」挑一张
    scored.sort(key=lambda cw: cw[0]["score"], reverse=True)
    kept = []
    for c, weight in scored:
        if all(_iou(c["box"], k["box"]) < 0.45 for k, _ in kept):
            kept.append((c, weight))
        if len(kept) >= 8:
            break

    pick, weight = max(kept, key=lambda cw: (round(cw[0]["score"] * cw[1], 2),
                                             cw[0]["box"][2] * cw[0]["box"][3]))
    b = pick["box"]
    return {
        "found": True,
        "x": b[0], "y": b[1], "w": b[2], "h": b[3],
        "score": pick["score"],
        "landmarks": pick["kps"],
        "image_w": int(w), "image_h": int(h),
        "model": MODEL_TAG, "passes": passes,
        "candidates": len(kept), "agreed": weight >= 1.0,
    }


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def _send(self, code, payload, ctype="application/json"):
        body = payload if isinstance(payload, bytes) else json.dumps(payload).encode()
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        if self.path.startswith("/health"):
            self._send(200, {"ok": True})
        elif self.path.startswith("/version"):
            self._send(200, {"model": MODEL_TAG, "score": SCORE, "multi_scale": True})
        else:
            self._send(404, {"error": "not found"})

    def do_POST(self):
        if not self.path.startswith("/detect"):
            self._send(404, {"error": "not found"})
            return
        try:
            length = int(self.headers.get("Content-Length", "0"))
            if length <= 0 or length > 30 * 1024 * 1024:
                self._send(400, {"error": "bad length"})
                return
            data = self.rfile.read(length)
            self._send(200, detect(data))
        except Exception as e:
            self._send(500, {"error": str(e)})
        finally:
            _trim_memory()

    def log_message(self, fmt, *args):
        sys.stderr.write("%s - %s\n" % (self.address_string(), fmt % args))


if __name__ == "__main__":
    srv = ThreadingHTTPServer(("0.0.0.0", PORT), Handler)
    print("face-detect listening on :%d model=%s score=%.2f" % (PORT, MODEL_TAG, SCORE), flush=True)
    srv.serve_forever()

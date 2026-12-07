"""Babepedia 头像人脸检测服务（独立于 Emby 插件）。

POST /detect  body = 图片二进制（jpg/png）  -> {"found":true,"x":..,"y":..,"w":..,"h":..,"score":..}
GET  /health  -> {"ok":true}
GET  /version -> {"model":"yunet-2023mar"}
"""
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

_detector = cv2.FaceDetectorYN.create(MODEL, "", (320, 320), SCORE, 0.3, 5000)
_lock = threading.Lock()


def detect(img_bytes):
    arr = np.frombuffer(img_bytes, np.uint8)
    img = cv2.imdecode(arr, cv2.IMREAD_COLOR)
    if img is None:
        return {"found": False, "error": "decode_failed"}

    h, w = img.shape[:2]
    with _lock:
        _detector.setInputSize((w, h))
        _, faces = _detector.detect(img)

    if faces is None or len(faces) == 0:
        return {"found": False}

    face = max(faces, key=lambda r: float(r[2]) * float(r[3]))
    return {
        "found": True,
        "x": float(face[0]), "y": float(face[1]),
        "w": float(face[2]), "h": float(face[3]),
        "score": float(face[-1]),
        "image_w": int(w), "image_h": int(h),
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
            self._send(200, {"model": "yunet-2023mar", "score": SCORE})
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

    def log_message(self, fmt, *args):
        sys.stderr.write("%s - %s\n" % (self.address_string(), fmt % args))


if __name__ == "__main__":
    srv = ThreadingHTTPServer(("0.0.0.0", PORT), Handler)
    print("face-detect listening on :%d model=%s score=%.2f" % (PORT, MODEL, SCORE), flush=True)
    srv.serve_forever()

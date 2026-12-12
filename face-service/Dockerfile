FROM python:3.11-slim

RUN apt-get update \
 && apt-get install -y --no-install-recommends libglib2.0-0 libgomp1 \
 && rm -rf /var/lib/apt/lists/*

ENV MALLOC_ARENA_MAX=2

RUN pip install --no-cache-dir opencv-python-headless==4.10.0.84 numpy==1.26.4

WORKDIR /app
COPY models/yunet.onnx /app/yunet.onnx
COPY server.py /app/server.py

EXPOSE 8790
HEALTHCHECK --interval=30s --timeout=5s --retries=3 CMD python3 -c "import urllib.request;urllib.request.urlopen('http://127.0.0.1:8790/health',timeout=3)"
CMD ["python3", "/app/server.py"]

# The local embedding worker (multilingual-e5-small, CPU only). The model is downloaded on first
# start into the /models volume, then loaded from there.
FROM python:3.12-slim
WORKDIR /app
ENV PYTHONDONTWRITEBYTECODE=1 PYTHONUNBUFFERED=1 \
    NUTRIPATH_EMBEDDING_HOST=0.0.0.0 NUTRIPATH_EMBEDDING_PORT=8092 \
    NUTRIPATH_MODEL_CACHE=/models HF_HUB_DISABLE_TELEMETRY=1
RUN pip install --no-cache-dir torch --index-url https://download.pytorch.org/whl/cpu
COPY requirements.txt ./
RUN pip install --no-cache-dir -r requirements.txt
COPY server.py ./
RUN useradd --create-home worker && mkdir -p /models && chown worker /models
USER worker
EXPOSE 8092
HEALTHCHECK --interval=30s --timeout=5s --start-period=180s CMD python -c "import urllib.request;urllib.request.urlopen('http://127.0.0.1:8092/ready',timeout=4)"
CMD ["python", "server.py"]

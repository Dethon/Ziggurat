FROM python:3.14-slim
COPY fuse-probe.py /probe.py
# 8080 for a session pool; a Foundry hosted agent is served on 8088 (PORT=8088).
ENV PORT=8080
EXPOSE 8080 8088
CMD ["sh", "-c", "exec python3 /probe.py --serve $PORT"]

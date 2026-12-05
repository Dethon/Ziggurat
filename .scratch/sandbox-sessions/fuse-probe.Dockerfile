FROM python:3.14-slim
COPY fuse-probe.py /probe.py
EXPOSE 8080
CMD ["python3", "/probe.py", "--serve", "8080"]

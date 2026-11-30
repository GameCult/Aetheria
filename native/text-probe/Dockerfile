# Build image of the text probe. Build context is tools/text-probe (it holds requirements.txt):
#   docker build -t aetheria-text-probe-build:2 -f native/text-probe/Dockerfile tools/text-probe
# The base image is python:3.13-slim (Debian), pinned by digest as in probe.lock (base_image).
FROM python:3.13-slim@sha256:9662417aace5ae7b8e2609cce472b72a8958e134ba372808abe9cc1a0c0125e6
ENV ATP_BUILD_IMAGE=aetheria-text-probe-build:2 DEBIAN_FRONTEND=noninteractive
RUN apt-get update \
 && apt-get install -y --no-install-recommends gcc-mingw-w64-x86-64-posix g++-mingw-w64-x86-64-posix \
      binutils-mingw-w64-x86-64 build-essential clang lld pkg-config ca-certificates curl xz-utils unzip file \
 && rm -rf /var/lib/apt/lists/*
COPY requirements.txt /opt/requirements.txt
RUN pip install --no-cache-dir -r /opt/requirements.txt

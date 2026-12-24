FROM ubuntu:24.04

RUN apt-get -o Acquire::Retries=3 update && \
    DEBIAN_FRONTEND=noninteractive apt-get -o Acquire::Retries=3 install -y --no-install-recommends \
      gcc libc6-dev gcc-mingw-w64-x86-64-win32 make nasm meson ninja-build pkg-config xz-utils bzip2 && \
    rm -rf /var/lib/apt/lists/*

WORKDIR /build

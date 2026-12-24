#!/bin/bash
set -euo pipefail

# Входные архивы доступны только для чтения. Компиляция идёт на диске контейнера.
export LC_ALL=C SOURCE_DATE_EPOCH=1795133900
cross=x86_64-w64-mingw32-
prefix=/build/deps
jobs=${1:-6}
mkdir -p "$prefix/include" "$prefix/lib" /out/licenses
while read -r sha url || [[ -n "$sha" ]]; do
    file=/sources/${url##*/}
    echo "$sha  $file" | sha256sum --check
    tar -xf "$file"
done < /recipe/sources.txt

make -C zlib-* -j"$jobs" -f win32/Makefile.gcc PREFIX="$cross" libz.a
cp zlib-*/{zlib.h,zconf.h} "$prefix/include/"
cp zlib-*/libz.a "$prefix/lib/"
make -C bzip2-* -j"$jobs" CC="${cross}gcc" AR="${cross}ar" RANLIB="${cross}ranlib" libbz2.a
cp bzip2-*/bzlib.h "$prefix/include/"
cp bzip2-*/libbz2.a "$prefix/lib/"

meson setup dav1d-build dav1d-1.* --cross-file dav1d-1.*/package/crossfiles/x86_64-w64-mingw32.meson \
    --prefix="$prefix" --libdir=lib --buildtype=release --default-library=static \
    -Denable_tests=false -Denable_tools=false
ninja -C dav1d-build -j"$jobs" install

cp zlib-*/LICENSE /out/licenses/zlib.txt
cp bzip2-*/LICENSE /out/licenses/bzip2.txt
cp dav1d-1.*/COPYING /out/licenses/dav1d.txt
cp dav1d-1.*/doc/PATENTS /out/licenses/dav1d-PATENTS.txt
python3 /recipe/notices.py > /out/licenses/notices.txt
cd ffmpeg-*
cp COPYING.LGPLv2.1 /out/licenses/FFmpeg-LGPL-2.1.txt
cp LICENSE.md /out/licenses/FFmpeg.md

# --enable-small убирает текстовые имена профилей, в том числе DTS-HD и Atmos.
export PKG_CONFIG_LIBDIR="$prefix/lib/pkgconfig"
./configure --target-os=mingw32 --arch=x86_64 --cross-prefix="$cross" \
    --pkg-config=pkg-config --pkg-config-flags=--static \
    --extra-cflags="-I$prefix/include" --extra-ldflags="-L$prefix/lib -static -Wl,--no-insert-timestamp" \
    --disable-autodetect --enable-static --disable-shared --enable-w32threads \
    --enable-zlib --enable-bzlib --enable-libdav1d \
    --disable-programs --enable-ffprobe --disable-doc --disable-debug \
    --disable-avdevice --disable-avfilter --disable-encoders --disable-muxers \
    --disable-network --disable-protocols --enable-protocol=file || { tail -100 ffbuild/config.log; exit 1; }
make -j"$jobs" ffprobe.exe
"${cross}objdump" -p ffprobe.exe | awk '/DLL Name:/ {print $3}' | sort -u > /out/imports.txt
cat /out/imports.txt
cp ffprobe.exe /out/
sha256sum ffprobe.exe

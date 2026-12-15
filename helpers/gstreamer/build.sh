#!/bin/sh
# Builds the GStreamer stack RoeSnip ships for MP4 on Linux (H.264 + AAC with no system plugins):
# GStreamer core/base/good/bad (LGPL-2.1+), orc (BSD), OpenH264 (BSD-2, built from source, never
# Cisco's binary) and vo-aacenc (Apache-2.0), all pinned by version and sha256 or commit. Output:
#   <out>/gst    shipped next to the RoeSnip executable (lib/, lib/gstreamer-1.0/, libexec/, licences)
#   <out>/tools  gst-launch-1.0 / gst-inspect-1.0 for checks, NOT shipped (they load <out>/gst/lib)
# The app picks this stack or the system one at start (Platform.Linux/GstStack.cs).
# Needs: cc, ninja, python3, pkg-config, flex, bison, nasm (x86_64), git, curl, xz, and the dev
# headers of glib-2.0, libpulse and zlib (the system's glib, libpulse and zlib are used at run time).
#   usage: sh helpers/gstreamer/build.sh <output dir>
set -eu
OUT=${1:?output dir}
HERE=$(cd "$(dirname "$0")" && pwd)
WORK=${RUNNER_TEMP:-/tmp}/roesnip-gst-build
SRC=$WORK/src
PREFIX=$WORK/prefix
GST_VERSION=1.28.10
ORC_VERSION=0.4.44
MESON_VERSION=1.12.1
OPENH264_VERSION=2.7.0
OPENH264_COMMIT=1bca62311e447fd9c39fc93de2c4b96cd5ce971c
VOAAC_VERSION=0.1.3

rm -rf "$WORK"
mkdir -p "$SRC" "$PREFIX"
cd "$SRC"

fetch() { # url sha256
  f=$(basename "$1")
  curl -fsSL --retry 3 -o "$f" "$1"
  echo "$2  $f" | sha256sum -c - >/dev/null
  case "$f" in *.tar.xz) tar -xJf "$f" ;; *) tar -xzf "$f" ;; esac
}
GST=https://gstreamer.freedesktop.org/src
fetch "$GST/gstreamer/gstreamer-$GST_VERSION.tar.xz" 041320e1889a998af84084546dbc4028d977727c4b9e247e67b6716dc0e597f8
fetch "$GST/gst-plugins-base/gst-plugins-base-$GST_VERSION.tar.xz" b8794b37bf24ab961444a32e4584d80718ef46f6172b5894a1cff472703520ab
fetch "$GST/gst-plugins-good/gst-plugins-good-$GST_VERSION.tar.xz" 1d5b4eadb355abebc73007431040802697331f50800b301369dcdbe1435ecd80
fetch "$GST/gst-plugins-bad/gst-plugins-bad-$GST_VERSION.tar.xz" d1f977b31a955f2e4056bf76e4140aedb6514dd4ac6cf827677053b6778b37ae
fetch "$GST/orc/orc-$ORC_VERSION.tar.xz" 4aeb97aea2b58224029dc2b23d7d064cfa990cb4fb8c4da440bcbe9c95bc5d2d
fetch "https://github.com/mesonbuild/meson/releases/download/$MESON_VERSION/meson-$MESON_VERSION.tar.gz" ab0a6ca09f8ef70c564c8241fb5a23957886a0b53fb58412b5e07eaf07dba743
fetch "https://downloads.sourceforge.net/project/opencore-amr/vo-aacenc/vo-aacenc-$VOAAC_VERSION.tar.gz" e51a7477a359f18df7c4f82d195dab4e14e7414cbd48cf79cc195fc446850f36
git clone --quiet https://github.com/cisco/openh264 "openh264-$OPENH264_VERSION"
git -C "openh264-$OPENH264_VERSION" checkout --quiet "$OPENH264_COMMIT"

# GStreamer 1.28 needs meson >= 1.4 (Ubuntu 24.04 ships 1.3): run the pinned release from source.
MESON="python3 $SRC/meson-$MESON_VERSION/meson.py"
export PKG_CONFIG_PATH="$PREFIX/lib/pkgconfig"
# One search list fits every file: gst/lib ($ORIGIN), gst/lib/gstreamer-1.0 ($ORIGIN/..),
# gst/libexec/gstreamer-1.0 ($ORIGIN/../../lib) and tools/ ($ORIGIN/../gst/lib).
RPATH='-Wl,-rpath,$ORIGIN:$ORIGIN/..:$ORIGIN/../../lib:$ORIGIN/../gst/lib'

mbuild() { # dir, meson options...
  d=$1; shift
  $MESON setup "$WORK/build-$(basename "$d")" "$SRC/$d" --prefix="$PREFIX" --libdir=lib \
    --buildtype=release -Ddefault_library=shared -Dc_link_args="$RPATH" -Dcpp_link_args="$RPATH" "$@"
  ninja -C "$WORK/build-$(basename "$d")" install >/dev/null
}

mbuild "orc-$ORC_VERSION" -Dauto_features=disabled -Dorc-test=disabled
mbuild "openh264-$OPENH264_VERSION" -Dtests=disabled
(
  cd "vo-aacenc-$VOAAC_VERSION"
  # 2013 config.guess predates some hosts: name the build triple.
  LDFLAGS="$RPATH" ./configure --quiet --prefix="$PREFIX" --libdir="$PREFIX/lib" --disable-static \
    --build="$(uname -m)-unknown-linux-gnu"
  make -j4 install >/dev/null
)
mbuild "gstreamer-$GST_VERSION" -Dauto_features=disabled -Dtools=enabled -Dregistry=true
mbuild "gst-plugins-base-$GST_VERSION" -Dauto_features=disabled -Dorc=enabled \
  -Dapp=enabled -Daudioconvert=enabled -Daudiomixer=enabled -Daudioresample=enabled \
  -Daudiotestsrc=enabled -Dvideoconvertscale=enabled -Dvideotestsrc=enabled
mbuild "gst-plugins-good-$GST_VERSION" -Dauto_features=disabled -Disomp4=enabled -Dpulse=enabled
mbuild "gst-plugins-bad-$GST_VERSION" -Dauto_features=disabled -Dvideoparsers=enabled \
  -Dopenh264=enabled -Dvoaacenc=enabled

# Ship only these plugins (every element the app's pipelines and probes name) and the libraries
# they pull in from the prefix; glib, libpulse, zlib and libc come from the system.
PLUGINS="coreelements app audioconvert audiomixer audioresample audiotestsrc videoconvertscale
  videotestsrc isomp4 pulseaudio videoparsersbad openh264 voaacenc"
rm -rf "$OUT/gst" "$OUT/tools"
mkdir -p "$OUT/gst/lib/gstreamer-1.0" "$OUT/gst/libexec/gstreamer-1.0" "$OUT/gst/licenses" "$OUT/tools"
for p in $PLUGINS; do
  cp "$PREFIX/lib/gstreamer-1.0/libgst$p.so" "$OUT/gst/lib/gstreamer-1.0/"
done
cp "$PREFIX/libexec/gstreamer-1.0/gst-plugin-scanner" "$OUT/gst/libexec/gstreamer-1.0/"
cp "$PREFIX/bin/gst-launch-1.0" "$PREFIX/bin/gst-inspect-1.0" "$OUT/tools/"

# Copy every NEEDED soname the prefix provides, transitively, as a plain file under its soname.
needed() { readelf -d "$1" | sed -n 's/.*(NEEDED).*\[\(.*\)\]/\1/p'; }
queue=$(ls "$OUT/gst/lib/gstreamer-1.0/"*.so "$OUT/gst/libexec/gstreamer-1.0/gst-plugin-scanner" "$OUT/tools/"*)
while [ -n "$queue" ]; do
  next=""
  for f in $queue; do
    for so in $(needed "$f"); do
      if [ -e "$PREFIX/lib/$so" ] && [ ! -e "$OUT/gst/lib/$so" ]; then
        cp -L "$PREFIX/lib/$so" "$OUT/gst/lib/$so"
        next="$next $OUT/gst/lib/$so"
      fi
    done
  done
  queue=$next
done
strip --strip-unneeded "$OUT/gst/lib/"*.so* "$OUT/gst/lib/gstreamer-1.0/"*.so \
  "$OUT/gst/libexec/gstreamer-1.0/gst-plugin-scanner" "$OUT/tools/"*

# The app keys its registry cache on this line and logs it.
echo "gstreamer $GST_VERSION, orc $ORC_VERSION, openh264 $OPENH264_VERSION, vo-aacenc $VOAAC_VERSION" > "$OUT/gst/STACK"
cp "$HERE/THIRD-PARTY-NOTICES.txt" "$OUT/gst/"
cp "$SRC/gstreamer-$GST_VERSION/COPYING" "$OUT/gst/licenses/LGPL-2.1.txt"
cp "$SRC/orc-$ORC_VERSION/COPYING" "$OUT/gst/licenses/orc-COPYING.txt"
cp "$SRC/openh264-$OPENH264_VERSION/LICENSE" "$OUT/gst/licenses/openh264-LICENSE.txt"
cp "$SRC/vo-aacenc-$VOAAC_VERSION/COPYING" "$OUT/gst/licenses/vo-aacenc-LICENSE-Apache-2.0.txt"
cp "$SRC/vo-aacenc-$VOAAC_VERSION/NOTICE" "$OUT/gst/licenses/vo-aacenc-NOTICE.txt"
chmod -R u+rwX,go+rX "$OUT/gst" "$OUT/tools"
du -sh "$OUT/gst"
echo "built $OUT/gst"

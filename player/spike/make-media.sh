#!/usr/bin/env bash
# Builds the hardware-spike test media (player-spec.md §11) into ./media.
# Videos use the worker's h264_1080p30 rendition settings (infrastructure.md §4.1), except the
# 20 Mbit/s stress file for S1. Every frame shows its number, so a drop is visible on screen too.
set -euo pipefail
cd "$(dirname "$0")"
mkdir -p media
FONT=$(fc-match -f '%{file}' monospace)
SECONDS_LONG=60

# Fine grain noise over a moving pattern keeps the encoder at its rate cap, like real footage.
video() { # name width height maxrate
  local name=$1 w=$2 h=$3 rate=$4
  ffmpeg -hide_banner -nostdin -y -loglevel error \
    -f lavfi -i "testsrc2=s=${w}x${h}:r=30:d=${SECONDS_LONG}" \
    -f lavfi -i "sine=f=440:sample_rate=48000:d=${SECONDS_LONG}" \
    -vf "noise=alls=24:allf=t+u,drawtext=fontfile=${FONT}:text='${name} %{n}':x=40:y=40:fontsize=64:fontcolor=white:box=1:boxcolor=black@0.7,format=yuv420p" \
    -c:v libx264 -preset medium -profile:v high -level:v 4.1 -crf 20 -maxrate "$rate" -bufsize "$((${rate%M} * 2))M" -g 60 \
    -c:a aac -b:a 128k -ar 48000 -ac 2 -movflags +faststart "media/${name}.mp4"
}

video land-12M 1920 1080 12M
video land-20M 1920 1080 20M
video portrait-12M 1080 1920 12M
# 10 s cuts (keyframes every 2 s, so a stream copy cuts cleanly) for playlists that switch often.
for name in land-12M portrait-12M; do
  ffmpeg -hide_banner -nostdin -y -loglevel error -i "media/${name}.mp4" -t 10 -c copy -movflags +faststart "media/${name}-10s.mp4"
done

# Images as the worker produces them (JPEG, PNG with alpha), plus odd sizes to tell the fits apart.
image() { # name width height ext
  ffmpeg -hide_banner -nostdin -y -loglevel error -f lavfi -i "testsrc2=s=$2x$3:d=1" -frames:v 1 \
    -vf "drawtext=fontfile=${FONT}:text='$1 $2x$3':x=(w-tw)/2:y=(h-th)/2:fontsize=48:fontcolor=white:box=1:boxcolor=black@0.7" \
    "media/$1.$4"
}
image land 1920 1080 jpg
image portrait 1080 1920 jpg
image small-4x3 800 600 jpg
ffmpeg -hide_banner -nostdin -y -loglevel error -f lavfi -i "color=c=red@0.0:s=1200x800,format=rgba" \
  -vf "drawbox=x=200:y=200:w=800:h=400:color=yellow@1:t=fill,drawtext=fontfile=${FONT}:text='alpha 1200x800':x=260:y=360:fontsize=56:fontcolor=black" \
  -frames:v 1 media/alpha.png

ls -l media

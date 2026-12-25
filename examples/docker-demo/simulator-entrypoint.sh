#!/bin/sh
set -eu
mkdir -p /app/media
if [ ! -s /app/media/sample.ps ]; then
  ffmpeg -y -f lavfi -i testsrc=size=640x480:rate=25 \
    -f lavfi -i sine=frequency=1000:sample_rate=44100 -t 3 \
    -c:v libx264 -preset veryfast -pix_fmt yuv420p -b:v 512k \
    -c:a mp2 -b:a 128k -f mpeg /app/media/sample.ps
fi
exec dotnet /app/GB28181.Simulator.dll "$@"

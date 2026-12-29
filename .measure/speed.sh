#!/bin/bash
# 1 GB in one file, and 1 GB in 20,000 files: reading, and copying to a new volume.
set -u
docker version --format 'server {{.Server.Version}}'; nproc; free -m | sed -n 2p; df -h / | tail -1
printf 'FROM busybox\nCMD ["sleep","3600"]\n' | docker build -q -t kf-speed - >/dev/null
run() {
  docker run -d --name "kf-sp-$1" --mount type=volume,src="kf-sp-$1",dst=/d kf-speed >/dev/null
  docker exec "kf-sp-$1" sh -c "$2"; docker stop -t 1 "kf-sp-$1" >/dev/null; sync; echo 3 | sudo tee /proc/sys/vm/drop_caches >/dev/null
  s=$(date +%s.%N); docker cp "kf-sp-$1:/d/." - | wc -c; e=$(date +%s.%N); echo "$1 read cold $(echo "$e-$s" | bc)"
  for i in 1 2; do
    sync; echo 3 | sudo tee /proc/sys/vm/drop_caches >/dev/null
    docker create --name kf-sp-c --mount type=volume,src="kf-sp-$1-$i",dst=/d,volume-nocopy=true kf-speed x >/dev/null
    s=$(date +%s.%N); docker cp "kf-sp-$1:/d/." - | docker cp - kf-sp-c:/d; e=$(date +%s.%N); sync; f=$(date +%s.%N)
    echo "$1 copy cold $(echo "$e-$s" | bc) with sync $(echo "$f-$s" | bc)"; docker rm kf-sp-c >/dev/null; docker volume rm "kf-sp-$1-$i" >/dev/null
  done
}
run one 'dd if=/dev/urandom of=/d/f bs=1M count=1024 2>/dev/null'
run many 'i=0; while [ $i -lt 200 ]; do mkdir /d/$i; dd if=/dev/urandom of=/tmp/b bs=1M count=5 2>/dev/null; (cd /d/$i; split -b 51200 -a 4 /tmp/b); i=$((i+1)); done; find /d -type f | wc -l'

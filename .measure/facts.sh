#!/bin/bash
# Prints facts about docker cp and volumes. Every name starts with kf-.
set -u
docker version --format 'server {{.Server.Version}}'
D=$(mktemp -d); cd "$D"
say() { printf '\n== %s\n' "$*"; }
printf 'FROM busybox\nRUN mkdir -p /data/sub /app/link-target && echo img>/data/from-image && echo x>/data/sub/y && chown -R 1234:1234 /data && ln -s /app/link-target /linked && echo l>/app/link-target/f\nUSER 1234\nCMD ["sleep","600"]\n' > Dockerfile
docker build -q -t kf-owned . >/dev/null
printf 'FROM busybox\nUSER 1234\nCMD ["sleep","600"]\n' > Dockerfile; docker build -q -t kf-nofolder . >/dev/null
printf 'FROM busybox AS b\nFROM scratch\nCOPY --from=b /bin/busybox /only\nUSER 1234\nENTRYPOINT ["/only","sleep","600"]\n' > Dockerfile; docker build -q -t kf-noshell . >/dev/null
printf 'FROM busybox\nVOLUME /data/sub\nWORKDIR /srv/app\nCMD ["sleep","600"]\n' > Dockerfile; docker build -q -t kf-nested . >/dev/null
docker run -d --name kf-old kf-owned >/dev/null
docker exec kf-old sh -c 'rm /data/from-image; echo mine>/data/mine; ln -s mine /data/lnk; chmod 600 /data/mine; mkfifo /data/pipe; echo h>/data/h1; ln /data/h1 /data/h2'
say "tar of /data/."; docker cp kf-old:/data/. - | tar --numeric-owner -tvf -
say "tar of link /linked/."; docker cp kf-old:/linked/. - | tar -tvf -
say "missing folder"; docker cp kf-old:/nope/. - | wc -c
say "folder is a file"; docker cp kf-old:/data/mine/. - 2>&1 | head -c 300
docker stop -t 1 kf-old >/dev/null
say "copy into nocopy volume with labels through a helper"
docker create --name kf-copy --mount type=volume,src=kf-v1,dst=/data,volume-nocopy=true,volume-label=squid.app=a,volume-label=squid.files=/data --network none kf-owned x >/dev/null; echo "create $?"
docker cp kf-old:/data/. - | docker cp - kf-copy:/data; echo "cp ${PIPESTATUS[*]}"
docker rm kf-copy >/dev/null
docker volume inspect kf-v1 --format '{{json .Labels}}'
docker run --rm --mount type=volume,src=kf-v1,dst=/data,volume-nocopy=true kf-owned sh -c 'ls -lan /data; [ -w /data ] && echo writable; cat /data/mine'
say "copy into an image that has no such folder"
docker create --name kf-copy --mount type=volume,src=kf-v2,dst=/deep/new/data,volume-nocopy=true kf-nofolder x >/dev/null
docker cp kf-old:/data/. - | docker cp - kf-copy:/deep/new/data; echo "cp ${PIPESTATUS[*]}"; docker rm kf-copy >/dev/null
docker run --rm --mount type=volume,src=kf-v2,dst=/deep/new/data kf-nofolder sh -c 'ls -lan /deep/new/data | head -4; [ -w /deep/new/data ] && echo writable'
say "empty source folder keeps its owner"
docker run --name kf-e --user 0 kf-nofolder sh -c 'mkdir /e; chown 77:88 /e; chmod 750 /e' ; docker create --name kf-copy --mount type=volume,src=kf-v3,dst=/e,volume-nocopy=true kf-nofolder x >/dev/null
docker cp kf-e:/e/. - | docker cp - kf-copy:/e; echo "cp ${PIPESTATUS[*]}"; docker rm kf-copy >/dev/null; docker run --rm --user 0 -v kf-v3:/e kf-nofolder ls -land /e
say "fresh volume, folder not in the image, other user"
docker run -d --name kf-n --mount type=volume,src=kf-v4,dst=/data kf-nofolder >/dev/null; docker exec kf-n sh -c '[ -w /data ]'; echo "writable exit $?"; docker cp kf-n:/data/. - | tar --numeric-owner -tvf - | head -1
say "no shell"; docker run -d --name kf-s --mount type=volume,src=kf-v5,dst=/data kf-noshell >/dev/null; docker exec kf-s sh -c '[ -w /data ]'; echo "exit $?"; docker cp kf-s:/data/. - | tar --numeric-owner -tvf - | head -1
docker image inspect kf-noshell --format '[{{.Config.User}}] [{{.Config.WorkingDir}}]'
say "nested VOLUME"; docker image inspect kf-nested --format '{{range $k, $v := .Config.Volumes}}{{println $k}}{{end}}|{{.Config.WorkingDir}}'
docker run -d --name kf-nest --mount type=volume,src=kf-v6,dst=/data kf-nested >/dev/null; docker inspect kf-nest --format '{{range .Mounts}}{{println .Type .Name .Destination}}{{end}}'
say "volume create on an existing one"; docker volume create --label squid.app=b kf-v1; docker volume inspect kf-v1 --format '{{json .Labels}}'
say "rm of a used volume"; docker volume rm kf-v6; echo "exit $?"
say "list by label"; docker volume ls -q --filter label=squid.app=a
say "a port that is taken leaves the volume"; docker run -d --name kf-p1 -p 18099:1 kf-owned >/dev/null; docker run -d --name kf-p2 -p 18099:1 --mount type=volume,src=kf-v7,dst=/data,volume-label=squid.app=a kf-owned 2>&1 | tail -1; docker rm -f kf-p2; docker volume inspect kf-v7 --format '{{json .Labels}}'

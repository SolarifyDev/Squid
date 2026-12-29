#!/bin/bash
# What B9a and E8 have to know. Every step says what it saw; none stops the others.
set -u
say() { printf '\n=== %s\n' "$*"; }
C=caddy:2.11.9
docker version --format 'docker {{.Server.Version}}'
docker pull -q $C >/dev/null; docker pull -q busybox >/dev/null; docker pull -q postgres:17 >/dev/null

say "1 proxy on a network of its own, app joined while it runs"
docker network create m-proxy >/dev/null
docker run -d --name m-app -p 28080:8080 busybox sh -c 'mkdir -p /www; echo one > /www/index.html; exec httpd -f -p 8080 -h /www' >/dev/null
before=$(docker inspect -f '{{.State.StartedAt}}' m-app)
docker network connect m-proxy m-app; echo "connect exit $?"
[ "$before" = "$(docker inspect -f '{{.State.StartedAt}}' m-app)" ] && echo "app not restarted"
curl -s -m 3 localhost:28080 | sed 's/^/old address still: /'
mkdir -p conf/apps
cat > conf/Caddyfile <<'X'
{
	admin localhost:2019
	auto_https off
}
import /etc/caddy/apps/*.caddy
X
printf 'http://shop.test {\n\treverse_proxy m-app:8080 {\n\t\tlb_try_duration 30s\n\t\tlb_try_interval 250ms\n\t}\n}\n' > conf/apps/shop.caddy
docker volume create m-conf >/dev/null; docker volume create m-data >/dev/null
docker create --name squid-proxy-m --network m-proxy --restart unless-stopped -p 80:80 -p 443:443 -p 443:443/udp -v m-conf:/etc/caddy -v m-data:/data --memory 128m $C >/dev/null
docker cp conf/. squid-proxy-m:/etc/caddy; docker start squid-proxy-m >/dev/null; sleep 3
curl -s -m 5 -H 'Host: shop.test' localhost | sed 's/^/through proxy: /'
docker stats --no-stream --format 'proxy memory at rest {{.MemUsage}}' squid-proxy-m

say "2 a swap: stop, rename, start (twice as long as usual): what a visitor sees"
( end=$((SECONDS+25)); while [ $SECONDS -lt $end ]; do curl -s -o /dev/null -m 40 -w '%{http_code} %{time_total}\n' -H 'Host: shop.test' localhost; sleep 0.2; done ) > hits &
sleep 3; docker stop -t 2 m-app >/dev/null; docker rename m-app m-app-previous; sleep 4
docker run -d --name m-app -p 28080:8080 --network m-proxy busybox sh -c 'sleep 2; mkdir -p /www; echo two > /www/index.html; exec httpd -f -p 8080 -h /www' >/dev/null
wait; awk '{n[$1]++; if($2>m)m=$2} END{for(c in n)print "status",c,"x",n[c]; print "longest wait",m}' hits
( end=$((SECONDS+6)); curl -s -m 8 -o /dev/null -w 'POST during a stop: %{http_code} %{time_total}\n' -H 'Host: shop.test' -d a=1 localhost ) &
docker stop -t 1 m-app >/dev/null; sleep 2; docker start m-app >/dev/null; wait

say "3 a bad file: checked, not loaded, the others stay"
printf 'http://bad.test {\n\treverse_proxyy x\n}\n' > bad.caddy; docker cp bad.caddy squid-proxy-m:/etc/caddy/apps/bad.caddy
docker exec squid-proxy-m caddy validate --config /etc/caddy/Caddyfile >/dev/null 2>v; echo "validate exit $?"; tail -1 v
docker exec squid-proxy-m caddy reload --config /etc/caddy/Caddyfile >/dev/null 2>&1; echo "reload exit $?"
curl -s -m 5 -H 'Host: shop.test' localhost | sed 's/^/still: /'
docker exec squid-proxy-m rm /etc/caddy/apps/bad.caddy

say "4 is the control interface reachable from an app"
ip=$(docker inspect -f '{{(index .NetworkSettings.Networks "m-proxy").IPAddress}}' squid-proxy-m)
docker exec m-app wget -qO- -T 3 "http://$ip:2019/config/" >/dev/null 2>&1; echo "admin from an app: exit $? (not 0 is good)"

say "5 the port is taken after a restart: does Docker try again"
docker stop squid-proxy-m >/dev/null
python3 -m http.server 80 >/dev/null 2>&1 & sudo python3 -m http.server 80 >/dev/null 2>&1 & sleep 2
docker start squid-proxy-m; echo "start exit $?"
docker inspect -f 'status {{.State.Status}} exit {{.State.ExitCode}} restarts {{.RestartCount}} error {{.State.Error}}' squid-proxy-m
sudo ss -ltnp 'sport = :80' | tail -n +2
for p in $(sudo ss -ltnp 'sport = :80' | grep -o 'pid=[0-9]*' | cut -d= -f2 | sort -u); do sudo kill "$p"; done; sleep 20
docker inspect -f 'freed 20 s ago: status {{.State.Status}}' squid-proxy-m
docker start squid-proxy-m >/dev/null; echo "start again exit $?"
say "5b the same across a restart of Docker itself"
docker update --restart unless-stopped squid-proxy-m >/dev/null
sudo systemctl stop docker.socket docker; sudo python3 -m http.server 80 >/dev/null 2>&1 & sleep 2
sudo systemctl start docker; sleep 8
docker inspect -f 'status {{.State.Status}} restarts {{.RestartCount}} error {{.State.Error}}' squid-proxy-m
for p in $(sudo ss -ltnp 'sport = :80' | grep -o 'pid=[0-9]*' | cut -d= -f2 | sort -u); do sudo kill "$p"; done; sleep 20
docker inspect -f 'freed 20 s ago: status {{.State.Status}}' squid-proxy-m

say "6 certificates without a public server: the test service answers, the name does not"
docker rm -f squid-proxy-m >/dev/null
cat > conf/Caddyfile <<'X'
{
	admin localhost:2019
	acme_ca https://acme-staging-v02.api.letsencrypt.org/directory
}
nobody-here.203-0-113-7.sslip.io {
	respond ok
}
X
docker run -d --name m-acme -p 80:80 -p 443:443 $C sleep 60 >/dev/null; docker cp conf/Caddyfile m-acme:/etc/caddy/Caddyfile
docker exec m-acme sh -c 'timeout 45 caddy run --config /etc/caddy/Caddyfile' 2>&1 | grep -iE 'error|obtain|challenge' | cut -c1-400 | head -12
docker rm -f m-acme >/dev/null

say "7 PostgreSQL 17: until ready, memory, password as a file, dump and restore of about 1 GB"
umask 077; head -c 24 /dev/urandom | base64 | tr -d '\n' > pw; docker volume create m-pg >/dev/null
docker create --name m-pg --network m-proxy --memory 512m --shm-size 128m -e POSTGRES_PASSWORD_FILE=/run/squid/password -e POSTGRES_USER=app -e POSTGRES_DB=app -v m-pg:/var/lib/postgresql/data postgres:17 >/dev/null
mkdir -p squid; cp pw squid/password; docker cp squid m-pg:/run/; t=$(date +%s%N); docker start m-pg >/dev/null
until docker exec m-pg pg_isready -q -h 127.0.0.1 -U app; do sleep 0.2; done; echo "ready after $(( ($(date +%s%N)-t)/1000000 )) ms"
docker inspect -f '{{json .Config.Env}}' m-pg | grep -c "$(cat pw)" | sed 's/^/password in inspect: /'
docker exec m-pg ls -ln /run/squid
docker stats --no-stream --format 'at rest {{.MemUsage}}' m-pg
docker exec m-pg psql -qU app -c "create table t as select g id, md5(g::text)||md5((g+1)::text) a, repeat(md5(g::text),4) b from generate_series(1,4500000) g"
docker exec m-pg psql -AtU app -c "select 'size '||pg_size_pretty(pg_database_size('app'))"
time docker exec m-pg pg_dump -U app -Fc -f /var/lib/postgresql/data/d.dump app
docker exec m-pg ls -l /var/lib/postgresql/data/d.dump
docker exec m-pg pg_restore --list /var/lib/postgresql/data/d.dump >/dev/null; echo "list exit $?"
docker exec m-pg sh -c 'head -c 1000000 /var/lib/postgresql/data/d.dump > /tmp/half; pg_restore --list /tmp/half >/dev/null'; echo "list of a cut dump exit $? (0 means --list does not see it)"
docker exec m-pg sh -c 'pg_restore -f /dev/null /tmp/half' >/dev/null 2>&1; echo "reading a cut dump to its end: exit $? (not 0 is good)"
docker exec m-pg createdb -U app two; time docker exec m-pg pg_restore -U app -d two /var/lib/postgresql/data/d.dump
docker stats --no-stream --format 'after the work {{.MemUsage}}' m-pg
docker stop -t 30 m-pg >/dev/null; docker inspect -f 'stop exit {{.State.ExitCode}}' m-pg; docker start m-pg >/dev/null
docker rm -f m-pg m-app m-app-previous >/dev/null

set -eu
cd /opt/squad-radio
if [ ! -e /etc/squad-radio.env ]; then
    umask 077
    relay=$(openssl rand -hex 32)
    access=$(openssl rand -hex 24)
    printf 'SQUAD_ACCESS=%s\nSQUAD_TURN_SECRET=%s\n' "$access" "$relay" > /etc/squad-radio.env
    printf '%s\n' 'SQUAD_ICE=[{"urls":"stun:radio.scanervilok.duckdns.org:3478"}]' 'SQUAD_TURN_URLS=turn:radio.scanervilok.duckdns.org:3478?transport=udp,turn:radio.scanervilok.duckdns.org:3478?transport=tcp' >> /etc/squad-radio.env
fi
umask 022
install -m 644 deploy/squad-radio.service /etc/systemd/system/
install -m 640 -o root -g turnserver deploy/turnserver.conf /etc/squad-radio-turn.conf
sed -n 's/^SQUAD_TURN_SECRET=/static-auth-secret=/p' /etc/squad-radio.env >> /etc/squad-radio-turn.conf
mkdir -p /etc/systemd/system/coturn.service.d
printf '%s\n' '[Service]' 'ExecStart=' 'ExecStart=/usr/bin/turnserver -c /etc/squad-radio-turn.conf --pidfile=' > /etc/systemd/system/coturn.service.d/squad-radio.conf
systemctl daemon-reload
systemctl enable --now squad-radio coturn
systemctl restart squad-radio coturn
if ! grep -qF 'import /opt/squad-radio/deploy/Caddyfile.radio' /etc/caddy/Caddyfile; then
    temp=$(mktemp /etc/caddy/Caddyfile.radio.XXXXXX)
    cp -p /etc/caddy/Caddyfile "$temp"
    printf '\nimport /opt/squad-radio/deploy/Caddyfile.radio\n' >> "$temp"
    caddy validate --adapter caddyfile --config "$temp"
    cp -p /etc/caddy/Caddyfile /etc/caddy/Caddyfile.before-squad-radio
    mv "$temp" /etc/caddy/Caddyfile
fi
systemctl reload caddy
systemctl is-active squad-radio coturn caddy

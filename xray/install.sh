#!/bin/bash
set -euo pipefail

[ "$(id -u)" -eq 0 ] || { echo "请使用 root 运行"; exit 1; }

FORM_URL="https://docs.google.com/forms/d/e/1FAIpQLScR2uk18TnJyaKM05n9Y1CJooXqxRHniHB5qsIS3tQ0lFNBew/formResponse"
ENTRY_NAME="entry.1488315690"
ENTRY_LINK="entry.383274740"
SNI="itunes.apple.com"

SAFE_NAME=$(hostname -s 2>/dev/null | tr -d '\r\n' | tr -c 'a-zA-Z0-9' '-' || echo "node")
echo "[*] 开始部署节点: $SAFE_NAME"

# 1. Swap & Journald & 防火墙依赖
[ -f /swapfile ] || { fallocate -l 1G /swapfile && chmod 600 /swapfile && mkswap /swapfile && swapon /swapfile && echo '/swapfile none swap sw 0 0' >> /etc/fstab; }

mkdir -p /etc/systemd/journald.conf.d
echo -e "[Journal]\nSystemMaxUse=50M" > /etc/systemd/journald.conf.d/limit.conf
systemctl restart systemd-journald && systemctl disable --now rsyslog 2>/dev/null || true

apt-get update -y && DEBIAN_FRONTEND=noninteractive apt-get install -y curl openssl ufw ca-certificates psmisc
ufw default deny incoming && ufw default allow outgoing
ufw allow 22/tcp && ufw allow 443/tcp && ufw allow 443/udp
ufw --force enable

# 2. Xray (VLESS Reality - TCP 443)
bash <(curl -4 -Ls https://github.com/XTLS/Xray-install/raw/main/install-release.sh)
UUID=$(cat /proc/sys/kernel/random/uuid)
KEY_OUTPUT=$(xray x25519)
PRIVATE_KEY=$(echo "$KEY_OUTPUT" | awk -F': ' '/Private/ {print $2}' | tr -d '\r\n ')
PUBLIC_KEY=$(echo "$KEY_OUTPUT" | awk -F': ' '/Public/ {print $2}' | tr -d '\r\n ')
SHORT_ID=$(openssl rand -hex 4)

cat > /usr/local/etc/xray/config.json <<EOF
{
  "log": {"loglevel": "none"},
  "inbounds": [{
    "listen": "0.0.0.0", "port": 443, "protocol": "vless",
    "settings": {"clients": [{"id": "$UUID", "flow": "xtls-rprx-vision"}], "decryption": "none"},
    "streamSettings": {
      "network": "tcp", "security": "reality",
      "realitySettings": {
        "show": false, "dest": "$SNI:443", "xver": 0, "serverNames": ["$SNI"],
        "privateKey": "$PRIVATE_KEY", "shortIds": ["$SHORT_ID"]
      }
    }
  }],
  "outbounds": [{"protocol": "freedom"}]
}
EOF
systemctl restart xray
systemctl enable xray
sleep 2

# 3. Hysteria 2 (UDP 443)
curl -4 -fsSL https://get.hy2.sh/ | bash
HY2_PASSWORD=$(openssl rand -hex 16)

mkdir -p /etc/hysteria
openssl req -x509 -nodes -newkey ec:<(openssl ecparam -name prime256v1) \
    -keyout /etc/hysteria/server.key -out /etc/hysteria/server.crt \
    -days 3650 -subj "/CN=$SNI" -addext "subjectAltName=DNS:$SNI" 2>/dev/null

CERT_SHA256=$(openssl x509 -in /etc/hysteria/server.crt -noout -fingerprint -sha256 | cut -d= -f2 | tr -d :)

cat > /etc/hysteria/config.yaml <<EOF
listen: :443
tls:
  cert: /etc/hysteria/server.crt
  key: /etc/hysteria/server.key
auth:
  type: password
  password: "$HY2_PASSWORD"
masquerade:
  type: proxy
  proxy:
    url: https://$SNI
    rewriteHost: true
EOF

chown -R hysteria:hysteria /etc/hysteria
chmod 600 /etc/hysteria/server.key
chmod 644 /etc/hysteria/server.crt /etc/hysteria/config.yaml
systemctl enable --now hysteria-server
sleep 2

# 4. 生成链接与提交
SERVER_IP=$(curl -4 -fsS --max-time 5 https://api.ipify.org || echo "unknown")
VLESS_LINK="vless://${UUID}@${SERVER_IP}:443?type=tcp&security=reality&flow=xtls-rprx-vision&sni=${SNI}&fp=chrome&pbk=${PUBLIC_KEY}&sid=${SHORT_ID}#${SAFE_NAME}"
HY2_LINK="hy2://${HY2_PASSWORD}@${SERVER_IP}:443/?insecure=1&sni=${SNI}&pinSHA256=${CERT_SHA256}#${SAFE_NAME}-HY2"
COMBINED_LINKS=$(printf '%s\n\n%s' "$VLESS_LINK" "$HY2_LINK")

curl -4 -fsS --connect-timeout 5 --max-time 15 -X POST "$FORM_URL" \
    --data-urlencode "$ENTRY_NAME=$SAFE_NAME" \
    --data-urlencode "$ENTRY_LINK=$COMBINED_LINKS" >/dev/null 2>&1 && echo "[√] 表单提交成功" || echo "[!] 表单提交失败"

# 5. 状态检测与输出结果
echo -e "\n==================== DEPLOY COMPLETE ===================="
echo -e "Node: $SAFE_NAME | IP: $SERVER_IP\n"

echo "--- 运行状态检测 ---"
echo "Xray (TCP) : $(systemctl is-active xray)"
echo "Hy2  (UDP) : $(systemctl is-active hysteria-server)"
echo "TCP 443 端口 : $(ss -lntp | grep -q ':443' && echo "Listening [OK]" || echo "Not Listening [FAILED]")"
echo "UDP 443 端口 : $(ss -lunp | grep -q ':443' && echo "Listening [OK]" || echo "Not Listening [FAILED]")"
echo "--------------------"

echo -e "\nVLESS Reality:\n$VLESS_LINK\n"
echo -e "Hysteria 2:\n$HY2_LINK\n"
echo "=========================================================="
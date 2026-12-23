#!/bin/sh
# What Stalwart's setup wizard does, without the browser: a domain and one user, through its API.
# The server has to run once to be set up, and again to serve CalDAV with what was set.
set -eu
server=http://localhost:8080
export STALWART_RECOVERY_ADMIN=admin:norn-compat

start() {
    /usr/local/bin/stalwart --config /etc/stalwart/config.json &
    pid=$!
    for _ in $(seq 100); do
        curl -fsS -o /dev/null -u "$STALWART_RECOVERY_ADMIN" $server/api/account 2>/dev/null && return
        sleep 0.2
    done
    echo "setup: Stalwart didn't start" >&2
    exit 1
}

# Runs JMAP calls ($1) and fails unless the answer contains $2.
jmap() {
    answer=$(curl -fsS -u "$STALWART_RECOVERY_ADMIN" -H 'Content-Type: application/json' $server/jmap/ \
        -d "{\"using\":[\"urn:ietf:params:jmap:core\",\"urn:stalwart:jmap\"],\"methodCalls\":[$1]}")
    case $answer in
        *"$2"*) ;;
        *) echo "setup: unexpected answer: $answer" >&2; exit 1 ;;
    esac
}

if [ ! -f /tmp/ready ]; then
    start
    jmap '["x:Bootstrap/set",{"update":{"singleton":{
        "defaultHostname":"mail.compat.test","defaultDomain":"compat.test",
        "requestTlsCertificate":false,"generateDkimKeys":false,
        "tracer":{"@type":"Stdout","enable":true,"level":"info","ansi":false}}}},"a"]' '"updated"'
    kill $pid && wait $pid || true

    start
    jmap '["x:Domain/query",{"filter":{}},"a"]' '"ids":["'
    domain=$(echo "$answer" | sed 's/.*"ids":\["\([^"]*\)".*/\1/')
    jmap '["x:Account/set",{"create":{"norn":{
        "@type":"User","name":"norn","domainId":"'"$domain"'","description":"Norn",
        "credentials":{"0":{"@type":"Password","secret":"norn-compat"}}}}},"a"]' '"created"'
    # The tests make more requests in a minute than its limits allow (1,000, or 100 before signing in).
    jmap '["x:Http/set",{"update":{"singleton":{"rateLimitAuthenticated":null,"rateLimitAnonymous":null}}},"a"]' '"updated"'
    kill $pid && wait $pid || true
    touch /tmp/ready
fi

unset STALWART_RECOVERY_ADMIN
exec /usr/local/bin/stalwart --config /etc/stalwart/config.json

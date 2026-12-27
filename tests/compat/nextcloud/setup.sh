#!/bin/sh
# Installs Nextcloud while its image is built, so that a container starts ready and forgets everything.
set -eu
cd /usr/src/nextcloud
occ() { php occ --no-interaction "$@"; }

occ maintenance:install --admin-user=admin --admin-pass=norn-compat --data-dir=/usr/src/nextcloud/data
occ config:system:set trusted_domains 1 --value=127.0.0.1
occ config:system:set htaccess.RewriteBase --value=/
occ maintenance:update:htaccess # /.well-known/caldav

# The tests make many lists and sign in wrongly on purpose; these limits would stop them.
occ config:system:set auth.bruteforce.protection.enabled --value=false --type=boolean
occ config:system:set ratelimit.protection.enabled --value=false --type=boolean
occ config:app:set dav rateLimitCalendarCreation --value=100000 --type=integer
occ config:app:set dav maximumCalendarsSubscriptions --value=-1 --type=integer

# Every request signs in, and checking a password is slow on purpose.
occ config:system:set hashingThreads --value=1 --type=integer
occ config:system:set hashingMemoryCost --value=8 --type=integer
occ config:system:set hashingTimeCost --value=1 --type=integer

occ app:disable password_policy # it asks a website whether the password has leaked
OC_PASS=norn-compat occ user:add --password-from-env --display-name=Norn norn

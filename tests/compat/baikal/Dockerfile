# Baikal has no official image, and the usual one (ckulka/baikal) is several versions behind.
FROM php:8.5-apache

ARG BAIKAL_VERSION=0.13.1
ADD --checksum=sha256:c24875733394dcf4f2f95bb18dac0e9eacc4392082e1960f08122c18304ccd56 \
    https://github.com/sabre-io/Baikal/releases/download/${BAIKAL_VERSION}/baikal-${BAIKAL_VERSION}.zip /tmp/baikal.zip

COPY setup.php /tmp/setup.php
RUN php -r '$zip = new PharData("/tmp/baikal.zip"); $zip->extractTo("/var/www");' \
    && php /tmp/setup.php ${BAIKAL_VERSION} \
    && chown -R www-data:www-data /var/www/baikal/Specific /var/www/baikal/config \
    && sed -i 's#/var/www/html#/var/www/baikal/html#' /etc/apache2/sites-available/000-default.conf \
    && printf '<Directory /var/www/baikal/html>\n  AllowOverride All\n  Require all granted\n</Directory>\n' > /etc/apache2/conf-enabled/baikal.conf \
    && a2enmod -q rewrite \
    && rm /tmp/baikal.zip /tmp/setup.php

FROM nextcloud:35.0.4-apache

# Served from where the image keeps its copy: it would copy that to a volume, which takes a while
# and outlives the container.
COPY setup.sh /setup.sh
RUN chown -R www-data:www-data /usr/src/nextcloud \
    && sed 's/\r$//' /setup.sh > /tmp/setup.sh \
    && su -s /bin/sh www-data -c 'PHP_MEMORY_LIMIT=512M sh /tmp/setup.sh' \
    && sed -i 's#/var/www/html#/usr/src/nextcloud#' /etc/apache2/sites-available/000-default.conf \
    && printf '<Directory /usr/src/nextcloud>\n  AllowOverride All\n  Require all granted\n</Directory>\n' > /etc/apache2/conf-enabled/nextcloud.conf
WORKDIR /usr/src/nextcloud
ENTRYPOINT ["apache2-foreground"]

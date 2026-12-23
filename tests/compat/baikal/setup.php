<?php
// What Baikal's web installer does, without the browser: its settings, its database and one user.
// Digest is what the installer offers first, so it's what most Baikal servers use.
$root = '/var/www/baikal';
$realm = 'BaikalDAV';
[$user, $password] = ['norn', 'norn-compat'];

file_put_contents("$root/config/baikal.yaml", <<<YAML
    system:
        configured_version: '{$argv[1]}'
        timezone: UTC
        card_enabled: false
        cal_enabled: true
        dav_auth_type: Digest
        admin_passwordhash: unused
        failed_access_message: ''
        auth_realm: $realm
        base_uri: ''
    database:
        encryption_key: compat
        backend: sqlite
        sqlite_file: $root/Specific/db/db.sqlite

    YAML);

@mkdir("$root/Specific/db", recursive: true);
$db = new PDO("sqlite:$root/Specific/db/db.sqlite");
$db->setAttribute(PDO::ATTR_ERRMODE, PDO::ERRMODE_EXCEPTION);
$db->exec(file_get_contents("$root/Core/Resources/Db/SQLite/db.sql"));
$db->prepare('INSERT INTO users (username, digesta1) VALUES (?, ?)')->execute([$user, md5("$user:$realm:$password")]);
$db->prepare('INSERT INTO principals (uri, email, displayname) VALUES (?, ?, ?)')->execute(["principals/$user", 'norn@compat.test', 'Norn']);
touch("$root/Specific/INSTALL_DISABLED");

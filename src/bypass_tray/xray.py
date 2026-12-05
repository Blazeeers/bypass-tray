"""Собственный клиент Xray: подписка, выбор живого сервера, локальный прокси.

Используется открытое ядро Xray и своя подписка. Работает в режиме локального
прокси — **без прав администратора**, без TUN-адаптера и без конфликта с
zapret (тот продолжает обрабатывать трафик как обычно).

Схема: браузер (системный прокси) → 127.0.0.1:<port> → Xray → сервер.
Российские сервисы уходят напрямую, заблокированные — через сервер.
"""

from __future__ import annotations

import base64
import ctypes
import hashlib
import http.client
import json
import os
import re
import shutil
import socket
import ssl
import subprocess
import sys
import threading
import time
import urllib.parse
import urllib.request
import zipfile
from pathlib import Path

from . import actions, activity, config

#: Ссылку на подписку каждый указывает свою в config.json — в репозитории её
#: нет намеренно: это персональный ключ доступа.
DEFAULT_SUBSCRIPTION = ""
DEFAULT_PORT = 10818

#: DNS в генерируемом конфиге. DoH по IP не требует системного резолвера,
#: поэтому работает и в сети с фильтрацией DNS; 77.88.8.8 — российский
#: резолвер для direct-доменов (РФ и private остаются напрямую).
DNS_DOH_SERVERS = ("https://1.1.1.1/dns-query", "https://dns.google/dns-query")
DNS_RU_SERVER = "77.88.8.8"
#: Bootstrap-резолв подписки и домена сервера до старта туннеля. Это обычный
#: JSON-ответ Cloudflare (``/dns-query`` + ``Accept: application/dns-json``).
DOH_BOOTSTRAP_URL = "https://1.1.1.1/dns-query"
#: IP DoH-серверов: их трафик в конфиге уводится в proxy, то есть DoH идёт
#: внутри туннеля. Домен сервера при этом берётся из ``dns.hosts`` (bootstrap),
#: иначе получился бы цикл «резолвим сервер через туннель к серверу».
DOH_IPS = ("1.1.1.1", "1.0.0.1", "8.8.8.8", "8.8.4.4")

#: Протоколы, которые умеем разбирать в outbound Xray. Подписка и свои
#: ссылки проходят через один разбор: маршрутизации протокол безразличен.
SUPPORTED_SCHEMES = ("vless", "vmess", "trojan", "ss")

#: Сколько ждём ответа от одного сервера и сколько всего тратим на подбор.
#: Подбор идёт под _LOCK: сорок серверов по пять секунд — это двести секунд,
#: на которые встают stop/switch из UI и надзирателя.
PROBE_TIMEOUT = 5.0
SEARCH_BUDGET = 25.0

#: Живость проверяется большой передачей через поднятый туннель, а не TCP-коннектом
#: и не чтением пары байт: у мёртвого сервера порт 443 открыт, а РКН рвёт
#: соединение после первых ~16 КБ. Эндпоинт Cloudflare отдаёт ровно 256 КБ.
VERIFY_HOST = "speed.cloudflare.com"
VERIFY_PATH = "/__down?bytes=262144"
#: Сколько байт обязаны получить, чтобы считать туннель живым (128 КБ —
#: заметно больше порога обрыва и вдвое меньше тела ответа).
VERIFY_MIN_BYTES = 131072
VERIFY_CHUNK = 65536
TUNNEL_VERIFY_TARGET = VERIFY_HOST
TUNNEL_VERIFY_TIMEOUT = 8.0
#: Сколько кандидатов проверяем за один вызов переключения (суммарно на оба
#: прохода). Каждый — перезапуск ядра и запрос через туннель, поэтому длинный
#: список не гоняем целиком: следующий вызов начнёт с ещё не проверенных.
SWITCH_VERIFY_LIMIT = 3

#: Файлы ядра, которые держим рядом с приложением.
CORE_FILES = ("xray.exe", "geoip.dat", "geosite.dat")
#: Официальный релиз Xray-core для Windows x64 — если своих файлов нет.
CORE_URL = ("https://github.com/XTLS/Xray-core/releases/latest/download/"
            "Xray-windows-64.zip")

#: Что ведём через прокси. YouTube и Discord здесь нет намеренно: их закрывает
#: zapret, и через прокси они только потеряют в скорости.
PROXY_DOMAINS = [
    "domain:instagram.com", "domain:cdninstagram.com",
    "domain:facebook.com", "domain:fb.com", "domain:fbcdn.net",
    "domain:x.com", "domain:twitter.com", "domain:t.co", "domain:twimg.com",
    "domain:tiktok.com", "domain:tiktokcdn.com",
    "domain:reddit.com", "domain:redd.it",
    "domain:linkedin.com", "domain:licdn.com",
    "domain:threads.net", "domain:medium.com", "domain:signal.org",
    # Telegram: клиент, веб-версии и Bot API (api/bot.telegram.org) — через прокси,
    # иначе Bot API блокируется DPI и боты/приём файлов не работают.
    "geosite:telegram",
    "domain:telegram.org", "domain:telegram.me", "domain:telegram.dog",
    "domain:telegram.space", "domain:t.me", "domain:tdesktop.com", "domain:telesco.pe",
    "domain:api.telegram.org", "domain:bot.telegram.org",
    "domain:web.telegram.org", "domain:webk.telegram.org", "domain:webz.telegram.org",
    "domain:bbc.com", "domain:cnn.com", "domain:dw.com",
    "domain:openai.com", "domain:chatgpt.com", "domain:anthropic.com", "domain:claude.ai",
]

#: YouTube и Discord: по умолчанию идут напрямую — их закрывает zapret.
#: Флаги у групп разные (``youtube_via_vpn`` и ``discord_via_proxy``),
#: поэтому и списки раздельные: одна группа может уйти в VPN, вторая остаться.
YOUTUBE_STREAM_DOMAINS = [
    "geosite:youtube",
    "domain:youtube.com", "domain:youtu.be", "domain:ytimg.com",
    "domain:googlevideo.com", "domain:youtube-nocookie.com",
    "domain:youtube.googleapis.com",
]
DISCORD_STREAM_DOMAINS = [
    "geosite:discord",
    "domain:discord.com", "domain:discord.gg", "domain:discordapp.com",
    "domain:discordapp.net", "domain:discord.media", "domain:discordcdn.com",
    "domain:gateway.discord.gg",
]
#: Обе группы вместе — для аудита маршрутов и списка обхода системного прокси.
STREAM_DOMAINS = YOUTUBE_STREAM_DOMAINS + DISCORD_STREAM_DOMAINS

YOUTUBE_GROUP = (
    "youtube.com", "youtu.be", "ytimg.com", "googlevideo.com",
    "youtube-nocookie.com", "youtube.googleapis.com",
)
DISCORD_GROUP = (
    "discord.com", "discord.gg", "discordapp.com", "discordapp.net",
    "discord.media", "discordcdn.com", "gateway.discord.gg",
)

RUNNING: dict = {}
_LOG_LIMIT = 4000
#: UI и надзиратель запускают Xray из разных потоков. Замок один на процесс:
#: второй ``start`` не должен поднимать второе ядро рядом с первым. RLock —
#: потому что ``switch_to`` внутри себя вызывает ``start``.
_LOCK = threading.RLock()


# ---- расположение ядра ----------------------------------------------------


def bin_dir() -> Path:
    if getattr(sys, "frozen", False):
        # ONEDIR: рядом с «Обходы.exe», а не внутри _internal.
        return Path(sys.executable).resolve().parent / "bin"
    return Path(__file__).resolve().parents[2] / "bin"


def xray_path() -> Path:
    configured = (config.load_config().get("xray_exe") or "")
    if configured and Path(configured).is_file():
        return Path(configured)
    return bin_dir() / "xray.exe"


def ensure_core(force: bool = False) -> Path | None:
    """Готовит локальную копию ядра Xray (и гео-файлов).

    Свои файлы в ``bin`` приоритетны. Если их нет — ядро скачивается из
    официального релиза Xray-core (Windows x64). ``force=True`` перекачивает
    ядро даже при наличии файлов — для пункта «Обновить всё».
    """
    target = bin_dir()
    target.mkdir(parents=True, exist_ok=True)
    if force and not _download_core(target):
        return None
    missing = [name for name in CORE_FILES if not (target / name).is_file()]
    if missing:
        if not _download_core(target):
            return None
        missing = [name for name in CORE_FILES if not (target / name).is_file()]
        if missing:
            return None
    candidate = target / "xray.exe"
    return candidate if candidate.is_file() else None


def _download_core(target: Path, timeout: int = 120) -> bool:
    """Скачивает Xray-windows-64.zip и раскладывает ядро в ``bin``.

    Сначала скачивается временный zip, проверяется его целостность, потом файлы
    пишутся в ``.part`` и только затем заменяют рабочие. При обрыве сети или
    битом архиве старые файлы остаются нетронутыми.
    """
    archive = target / f"core-{os.getpid()}.zip.part"
    staged: dict[str, Path] = {}
    try:
        request = urllib.request.Request(CORE_URL, headers={"User-Agent": "bypass-tray"})
        with urllib.request.urlopen(request, timeout=timeout) as response:
            with open(archive, "wb") as handle:
                while True:
                    chunk = response.read(262144)
                    if not chunk:
                        break
                    handle.write(chunk)
        wanted = {name.lower(): name for name in CORE_FILES}
        with zipfile.ZipFile(archive) as bundle:
            members: dict[str, str] = {}
            for member in bundle.namelist():
                leaf = member.rsplit("/", 1)[-1].lower()
                if leaf in wanted and leaf not in members:
                    members[leaf] = member
            if "xray.exe" not in members:
                return False
            for leaf, member in members.items():
                part = target / f"{wanted[leaf]}.part-{os.getpid()}"
                with bundle.open(member) as src, open(part, "wb") as dst:
                    shutil.copyfileobj(src, dst)
                staged[leaf] = part
        for leaf, part in staged.items():
            if part.stat().st_size <= 1024 * 1024:
                return False
        for leaf, part in staged.items():
            os.replace(part, target / wanted[leaf])
        return True
    except Exception:  # noqa: BLE001
        return False
    finally:
        for part in staged.values():
            try:
                part.unlink(missing_ok=True)
            except OSError:
                pass
        try:
            archive.unlink(missing_ok=True)
        except OSError:
            pass


# ---- ссылки: подписка и свои конфиги --------------------------------------


#: Разделитель нескольких ссылок в одной строке. Режем только там, где после
#: запятой/точки с запятой начинается новая ссылка: запятая во фрагменте
#: («#Сервер, Германия») остаётся частью имени.
_LINK_SEPARATOR = re.compile(
    r"[,;]\s*(?=(?:vless|vmess|trojan|ss)://)", re.IGNORECASE)


def _b64_text(value: str) -> str:
    """Мягко декодирует base64: мусор и битые данные дают пустую строку.

    Подписки приходят и обычным текстом, и base64 (иногда urlsafe, без
    выравнивания), поэтому ошибка разбора здесь — рядовой случай, а не сбой.
    """
    raw = "".join((value or "").split())
    if not raw:
        return ""
    raw = raw.replace("-", "+").replace("_", "/")
    raw += "=" * (-len(raw) % 4)
    try:
        return base64.b64decode(raw).decode("utf-8", "replace")
    except (TypeError, ValueError):
        return ""


def _json_name(item: dict) -> str:
    """Имя JSON-сервера: remarks/name/ps/tag, служебные теги не считаются."""
    for key in ("remarks", "name", "ps", "tag"):
        value = str(item.get(key) or "").strip()
        if value and value not in ("proxy", "direct", "block", "api"):
            return value
    return ""


def _json_host(host: str) -> str:
    """Адрес для ссылки: IPv6 — в квадратных скобках."""
    host = str(host or "").strip()
    if ":" in host and not host.startswith("["):
        return f"[{host}]"
    return host


def _json_first(value, fallback: dict) -> dict:
    """Первый словарь списка (``vnext``/``servers``/``users``), иначе fallback."""
    if isinstance(value, list) and value and isinstance(value[0], dict):
        return value[0]
    return fallback


def _json_stream_query(item: dict) -> dict[str, str]:
    """Параметры query ссылки из ``streamSettings`` outbound Xray."""
    stream = item.get("streamSettings")
    stream = stream if isinstance(stream, dict) else {}
    network = str(stream.get("network") or "tcp").strip() or "tcp"
    security = str(stream.get("security") or "none").strip() or "none"
    query: dict[str, str] = {"type": network, "security": security}
    tls = stream.get("tlsSettings")
    tls = tls if isinstance(tls, dict) else {}
    reality = stream.get("realitySettings")
    reality = reality if isinstance(reality, dict) else {}
    if tls:
        if tls.get("serverName"):
            query["sni"] = str(tls["serverName"])
        if tls.get("fingerprint"):
            query["fp"] = str(tls["fingerprint"])
        alpn = tls.get("alpn")
        if isinstance(alpn, list) and alpn:
            query["alpn"] = ",".join(str(value) for value in alpn)
    if reality:
        if reality.get("serverName"):
            query["sni"] = str(reality["serverName"])
        if reality.get("fingerprint"):
            query["fp"] = str(reality["fingerprint"])
        if reality.get("publicKey"):
            query["pbk"] = str(reality["publicKey"])
        if reality.get("shortId"):
            query["sid"] = str(reality["shortId"])
    if network == "ws":
        ws = stream.get("wsSettings")
        ws = ws if isinstance(ws, dict) else {}
        query["path"] = str(ws.get("path") or "/")
        headers = ws.get("headers")
        host = (headers or {}).get("Host") if isinstance(headers, dict) else None
        if host:
            query["host"] = str(host)
    elif network == "grpc":
        grpc = stream.get("grpcSettings")
        grpc = grpc if isinstance(grpc, dict) else {}
        if grpc.get("serviceName"):
            query["serviceName"] = str(grpc["serviceName"])
    return query


def _json_link(protocol: str, userinfo: str, host: str, port,
               query: dict[str, str], name: str) -> str:
    """Ссылка ``vless``/``trojan`` из полей JSON: userinfo@host:port?query#name."""
    fragment = "#" + urllib.parse.quote(name) if name else ""
    params = urllib.parse.urlencode(query) if query else ""
    return (f"{protocol}://{userinfo}@{_json_host(host)}:{port}"
            + (f"?{params}" if params else "") + fragment)


def _json_server_link(item: dict) -> str | None:
    """Одна запись JSON (outbound Xray или плоский сервер) → ссылка."""
    protocol = str(item.get("protocol") or item.get("type") or "").strip().lower()
    if protocol == "shadowsocks":
        protocol = "ss"
    if protocol not in SUPPORTED_SCHEMES:
        return None
    settings = item.get("settings")
    settings = settings if isinstance(settings, dict) else {}
    name = _json_name(item)

    if protocol == "vless":
        node = _json_first(settings.get("vnext"), item)
        user = _json_first(node.get("users"), node)
        host = node.get("address") or item.get("address")
        port = node.get("port") or item.get("port")
        uid = (user.get("id") or user.get("uuid")
               or item.get("id") or item.get("uuid"))
        if not (host and port and uid):
            return None
        query = _json_stream_query(item)
        flow = user.get("flow") or node.get("flow") or item.get("flow") or ""
        if flow:
            query["flow"] = str(flow)
        return _json_link("vless", urllib.parse.quote(str(uid)), host, port,
                          query, name)

    if protocol == "vmess":
        node = _json_first(settings.get("vnext"), item)
        user = _json_first(node.get("users"), node)
        host = node.get("address") or item.get("address")
        port = node.get("port") or item.get("port")
        uid = user.get("id") or item.get("id")
        if not (host and port and uid):
            return None
        stream = item.get("streamSettings")
        stream = stream if isinstance(stream, dict) else {}
        tls = stream.get("tlsSettings")
        tls = tls if isinstance(tls, dict) else {}
        ws = stream.get("wsSettings")
        ws = ws if isinstance(ws, dict) else {}
        headers = ws.get("headers")
        header_host = (headers or {}).get("Host") if isinstance(headers, dict) else ""
        security = str(stream.get("security") or "none")
        payload = {
            "v": "2", "ps": name, "add": str(host), "port": str(port),
            "id": str(uid),
            "aid": str(user.get("alterId") or 0),
            "scy": str(user.get("security") or "auto"),
            "net": str(stream.get("network") or "tcp"),
            "type": "none",
            "host": str(header_host or ""),
            "path": str(ws.get("path") or ""),
            "tls": "" if security == "none" else security,
            "sni": str(tls.get("serverName") or ""),
            "fp": str(tls.get("fingerprint") or "chrome"),
        }
        alpn = tls.get("alpn")
        if isinstance(alpn, list) and alpn:
            payload["alpn"] = ",".join(str(value) for value in alpn)
        encoded = base64.b64encode(
            json.dumps(payload, ensure_ascii=False).encode("utf-8")).decode("ascii")
        return "vmess://" + encoded

    if protocol == "trojan":
        node = _json_first(settings.get("servers"), item)
        host = node.get("address") or item.get("address")
        port = node.get("port") or item.get("port")
        password = node.get("password") or item.get("password")
        if not (host and port and password):
            return None
        query = _json_stream_query(item)
        flow = node.get("flow") or item.get("flow") or ""
        if flow:
            query["flow"] = str(flow)
        return _json_link("trojan", urllib.parse.quote(str(password), safe=""),
                          host, port, query, name)

    # shadowsocks
    node = _json_first(settings.get("servers"), item)
    host = node.get("address") or item.get("address")
    port = node.get("port") or item.get("port")
    method = node.get("method") or item.get("method")
    password = node.get("password") or item.get("password")
    if not (host and port and method and password):
        return None
    userinfo = base64.b64encode(
        f"{method}:{password}".encode("utf-8")).decode("ascii")
    plugin = str(node.get("plugin") or item.get("plugin") or "").strip()
    query: dict[str, str] = {}
    if plugin:
        source = "obfs-local" if plugin == "obfs" else plugin
        opts = str(node.get("pluginOpts") or item.get("pluginOpts") or "").strip()
        pieces = [source]
        for piece in opts.split(";"):
            piece = piece.strip()
            if not piece:
                continue
            key, sep, value = piece.partition("=")
            if source == "obfs-local" and key == "host":
                key = "obfs-host"
            pieces.append(f"{key}={value}" if sep else key)
        query["plugin"] = ";".join(pieces)
    fragment = "#" + urllib.parse.quote(name) if name else ""
    params = urllib.parse.urlencode(query) if query else ""
    return (f"ss://{userinfo}@{_json_host(host)}:{port}"
            + (f"?{params}" if params else "") + fragment)


def _links_from_json_object(data: dict) -> list[str]:
    """Ссылки из JSON-объекта: Xray-конфиг (``outbounds``) или ``servers``."""
    links: list[str] = []
    for key in ("outbounds", "servers"):
        value = data.get(key)
        if not isinstance(value, list):
            continue
        for item in value:
            if not isinstance(item, dict):
                continue
            try:
                link = _json_server_link(item)
            except (TypeError, ValueError):
                link = None
            if link:
                links.append(link)
    return links


def links_from_text(text: str) -> list[str]:
    """Достаёт ссылки поддерживаемых протоколов из произвольного текста.

    Принимает построчный список ссылок, base64-подписку (в том числе
    закодированную дважды), JSON-массив или конфиг Xray, несколько ссылок
    в одной строке
    через запятую — содержимое файла или буфера обмена. Всё, что не является
    ссылкой ``vless``/``vmess``/``trojan``/``ss``, молча отбрасывается;
    повторы убираются с сохранением порядка. На мусор не бросает исключений.
    """
    found: list[str] = []
    seen: set[str] = set()

    def take(block: str, depth: int) -> None:
        block = (block or "").replace("\ufeff", "")
        stripped = block.strip()
        # JSON-массив или объект: и одной строкой, и разложенный по строкам.
        if (depth < 3 and stripped[:1] in ("[", "{")
                and stripped[-1:] in ("]", "}")):
            try:
                data = json.loads(stripped)
            except ValueError:
                data = None
            if isinstance(data, list):
                for item in data:
                    if isinstance(item, str):
                        take(item, depth + 1)
                return
            if isinstance(data, dict):
                # Конфиг Xray (outbounds) или список серверов: конвертируем
                # записи в ссылки, дальше их разбирает тот же take.
                for link in _links_from_json_object(data):
                    take(link, depth + 1)
                return
        if "://" not in block:
            # Рекурсия по факту удачного декодирования, а не по наличию
            # «://»: иначе base64 от base64 не разбирался бы.
            if depth < 3:
                decoded = _b64_text(block)
                if decoded and decoded != block:
                    take(decoded, depth + 1)
            return
        for raw in block.splitlines():
            # Скобки, кавычки и запятые — от JSON-массивов и CSV.
            line = raw.strip().strip('[]",').strip()
            if not line:
                continue
            if "://" not in line:
                if depth < 3:
                    decoded = _b64_text(line)
                    if decoded and decoded != line:
                        take(decoded, depth + 1)
                continue
            for piece in _LINK_SEPARATOR.split(line):
                link = piece.strip().strip('[]",').strip()
                if "://" not in link:
                    continue
                scheme = link.split("://", 1)[0].strip().lower()
                if scheme in SUPPORTED_SCHEMES and link not in seen:
                    seen.add(link)
                    found.append(link)

    take(text if isinstance(text, str) else "", 0)
    return found


def user_links(cfg: dict | None = None) -> list[str]:
    """Свои ссылки из ``cfg['xray_links']`` — списком или одной строкой."""
    cfg = cfg if cfg is not None else config.load_config()
    value = cfg.get("xray_links")
    if isinstance(value, str):
        return links_from_text(value)
    if isinstance(value, (list, tuple)):
        text = "\n".join(item for item in value if isinstance(item, str))
        return links_from_text(text)
    return []


def _cache_subscription(links) -> None:
    """Сохранить узлы подписки для экрана VPN (без ссылок и URL).

    Кэш вспомогательный: его сбой не должен ломать подключение, поэтому
    ошибка пишется в журнал, а не пробрасывается наверх.
    """
    try:
        from . import vpn_subscription

        vpn_subscription.save_links(links)
    except Exception as exc:  # noqa: BLE001 - кэш не участвует в VPN
        activity.log(
            f"кэш подписки не обновлён: {type(exc).__name__}", kind="warn")


def _cache_subscription_error(error: str) -> None:
    """Отметить в кэше неудачную загрузку подписки, сохранив прежние узлы."""
    try:
        from . import vpn_subscription

        vpn_subscription.save_failed(error)
    except Exception as exc:  # noqa: BLE001 - кэш не участвует в VPN
        activity.log(
            f"кэш подписки не обновлён: {type(exc).__name__}", kind="warn")


def collect_links(cfg: dict | None = None) -> list[str]:
    """Все доступные ссылки: свои конфиги плюс подписка, без повторов.

    Подписка необязательна: не скачалась — работаем на своих ссылках и
    предупреждаем в журнале. Без источников — ``ValueError`` с причиной.
    """
    cfg = cfg if cfg is not None else config.load_config()
    links = user_links(cfg)
    url = cfg.get("xray_subscription") or DEFAULT_SUBSCRIPTION
    failure = ""
    if url:
        try:
            fetched = fetch_subscription(url)
            links += fetched
            _cache_subscription(fetched)
        except Exception as exc:  # noqa: BLE001
            # Подписка — дополнительный источник: её сетевые и форматные
            # сбои не должны обнулять уже введённые свои ссылки. В журнал
            # идёт только тип ошибки: в ссылке персональный ключ.
            failure = type(exc).__name__
            _cache_subscription_error(failure)
    result: list[str] = []
    seen: set[str] = set()
    for link in links:
        if isinstance(link, str) and link and link not in seen:
            seen.add(link)
            result.append(link)
    if not result:
        if failure:
            raise ValueError(
                f"подписка не скачалась ({failure}); своих конфигов нет")
        raise ValueError("нет конфигов: укажите подписку или свои ссылки")
    if failure:
        # Локальный импорт: activity тянет config, а xray импортируется из
        # него же — на уровне модуля это дало бы цикл.
        from . import activity

        activity.log(
            f"подписка не скачалась ({failure}) — работаю на своих конфигах",
            kind="warn")
    return result


def _doh_lookup(host: str, timeout: float) -> dict:
    """JSON-ответ DoH (Cloudflare); пустой словарь при любой ошибке."""
    query = urllib.parse.urlencode({"name": host, "type": "A"})
    request = urllib.request.Request(
        f"{DOH_BOOTSTRAP_URL}?{query}",
        headers={"Accept": "application/dns-json",
                 "User-Agent": "bypass-tray"},
    )
    # Bootstrap идёт мимо системного прокси и мимо системного DNS: иначе при
    # фильтрации DNS мы бы снова зависели от того, что как раз сломано.
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    with opener.open(request, timeout=max(1.0, float(timeout))) as response:
        raw = response.read(64 * 1024)
    try:
        data = json.loads(raw.decode("utf-8", "replace"))
    except (ValueError, TypeError):
        return {}
    return data if isinstance(data, dict) else {}


def doh_resolve(host: str, timeout: float = 4.0) -> list[str]:
    """A-записи имени через DoH, без системного резолвера.

    Используется как bootstrap до старта туннеля: подписка и адрес сервера
    должны резолвиться даже там, где системный DNS фильтруется.
    """
    host = str(host or "").strip()
    if not host:
        return []
    if _is_ip_like(host):
        return [host]
    try:
        data = _doh_lookup(host, timeout)
    except Exception:  # noqa: BLE001
        return []
    result: list[str] = []
    for answer in data.get("Answer") or []:
        if not isinstance(answer, dict):
            continue
        try:
            answer_type = int(answer.get("type") or 0)
        except (TypeError, ValueError):
            continue
        if answer_type != 1:
            continue
        value = str(answer.get("data") or "").strip()
        if value and value not in result:
            result.append(value)
    return result


def _bootstrap_get(url: str, timeout: float) -> tuple[int, bytes] | None:
    """GET через IP из DoH, сохраняя SNI и ``Host`` исходного имени.

    ``None`` — bootstrap не применим (не https/имя уже IP) или не удался:
    вызывающий откатывается на обычный запрос.
    """
    parts = urllib.parse.urlsplit(url)
    host = parts.hostname or ""
    if parts.scheme != "https" or not host or _is_ip_like(host):
        return None
    ips = doh_resolve(host, timeout=min(float(timeout), 5.0))
    if not ips:
        return None
    port = parts.port or 443
    path = parts.path or "/"
    if parts.query:
        path += "?" + parts.query
    context = ssl.create_default_context()
    for ip in ips[:2]:
        raw = None
        connection = None
        response = None
        try:
            raw = socket.create_connection((ip, port), timeout=timeout)
            sock = context.wrap_socket(raw, server_hostname=host)
            connection = http.client.HTTPSConnection(
                host, port, timeout=timeout, context=context)
            connection.sock = sock
            connection.request("GET", path, headers={
                "User-Agent": "v2rayNG/1.8", "Host": host})
            response = connection.getresponse()
            return int(response.status), response.read(4 * 1024 * 1024)
        except Exception:  # noqa: BLE001
            continue
        finally:
            if response is not None:
                try:
                    response.close()
                except OSError:
                    pass
            if connection is not None:
                try:
                    connection.close()
                except OSError:
                    pass
            elif raw is not None:
                try:
                    raw.close()
                except OSError:
                    pass
    return None


def fetch_subscription(url: str | None = None, timeout: int = 25) -> list[str]:
    """Возвращает ссылки vless/vmess/trojan/ss из подписки.

    Подписка отдаёт либо готовый список ссылок, либо base64 с ним. Ссылка
    берётся из ``config.json`` (поле ``xray_subscription``): в коде её нет,
    потому что это персональный ключ.
    """
    url = url or config.load_config().get("xray_subscription") or DEFAULT_SUBSCRIPTION
    if not url:
        raise ValueError(
            "не задана подписка: укажите xray_subscription в config.json"
        )
    # Сначала пробуем bootstrap через DoH: в сети с фильтрацией DNS обычный
    # urlopen упал бы на резолве домена подписки. Не вышло — обычный путь.
    bootstrapped = _bootstrap_get(url, timeout)
    if bootstrapped is not None:
        status, raw = bootstrapped
        if 200 <= status < 300:
            return links_from_text(raw.decode("utf-8", "replace"))
        # Не-2xx через bootstrap — не приговор: пробуем обычный путь, чтобы
        # подписка за CDN/редиректом не отваливалась из-за особенностей DoH.
    request = urllib.request.Request(url, headers={"User-Agent": "v2rayNG/1.8"})
    with urllib.request.urlopen(request, timeout=timeout) as response:
        text = response.read().decode("utf-8", "replace")
    return links_from_text(text)


def _alpn_values(value: str | None) -> list[str]:
    """ALPN из строки через запятую: ``h2,http/1.1`` → ``["h2", "http/1.1"]``."""
    return [item.strip() for item in str(value or "").split(",") if item.strip()]


def parse_vless(link: str) -> dict:
    """Разбирает ``vless://`` в описание сервера и outbound для Xray."""
    parts = urllib.parse.urlsplit(link)
    query = dict(urllib.parse.parse_qsl(parts.query))
    name = urllib.parse.unquote(parts.fragment or "") or (parts.hostname or "сервер")
    try:
        port = int(parts.port or 443)
    except ValueError:
        # Адрес в сообщение не попадает целиком: в netloc был бы id.
        raise ValueError(
            f"неверный порт в ссылке vless: {parts.netloc.rsplit('@', 1)[-1]}"
        ) from None

    transport = query.get("type", "tcp")
    stream: dict = {
        "network": transport,
        "security": query.get("security", "none"),
    }
    if query.get("security") == "reality":
        stream["realitySettings"] = {
            "serverName": query.get("sni", ""),
            "fingerprint": query.get("fp", "chrome"),
            "publicKey": query.get("pbk", ""),
            "shortId": query.get("sid", ""),
        }
    elif query.get("security") == "tls":
        tls_settings = {
            "serverName": query.get("sni", parts.hostname or ""),
            "fingerprint": query.get("fp", "chrome"),
        }
        alpn = _alpn_values(query.get("alpn"))
        if alpn:
            tls_settings["alpn"] = alpn
        stream["tlsSettings"] = tls_settings
    if transport == "grpc":
        stream["grpcSettings"] = {
            "serviceName": query.get("serviceName", ""),
            "multiMode": query.get("mode", "") == "gun",
        }
    elif transport == "ws":
        ws: dict = {"path": query.get("path", "/")}
        if query.get("host"):
            ws["headers"] = {"Host": query["host"]}
        stream["wsSettings"] = ws

    flow = query.get("flow", "")
    if flow and transport != "tcp":
        # XTLS flow живёт только на tcp; на ws/grpc ядро конфиг отвергнет.
        _warn_once(
            f"vless-flow-{transport}",
            f"vless: flow «{flow}» без tcp ({transport}) — отброшен")
        flow = ""

    outbound = {
        "tag": "proxy",
        "protocol": "vless",
        "settings": {
            "vnext": [{
                "address": parts.hostname,
                "port": port,
                "users": [{
                    "id": urllib.parse.unquote(parts.username or ""),
                    "encryption": "none",
                    "flow": flow,
                }],
            }]
        },
        "streamSettings": stream,
    }
    return {
        "name": name,
        "host": parts.hostname,
        "port": port,
        "outbound": outbound,
        "link": link,
    }


def parse_vmess(link: str) -> dict:
    """Разбирает ``vmess://`` (base64 JSON) в описание сервера и outbound."""
    body = link.strip()
    if body.lower().startswith("vmess://"):
        body = body[len("vmess://"):]
    body = body.split("#", 1)[0]
    try:
        data = json.loads(_b64_text(body))
    except (TypeError, ValueError):
        raise ValueError("vmess: ссылка не декодируется") from None
    if not isinstance(data, dict):
        raise ValueError("vmess: ссылка не декодируется")

    host = str(data.get("add") or "").strip()
    try:
        # Порт встречается и числом, и строкой, и как 443.0 из чужого JSON.
        port = int(float(str(data.get("port") or 0)))
    except (TypeError, ValueError):
        port = 0
    user_id = str(data.get("id") or "").strip()
    if not host:
        raise ValueError("vmess: в ссылке нет адреса сервера")
    if not 0 < port < 65536:
        raise ValueError("vmess: неверный порт")
    if not user_id:
        raise ValueError("vmess: в ссылке нет id пользователя")

    net = str(data.get("net") or "tcp").strip() or "tcp"
    # Провайдеры пишут TLS по-разному: tls, reality, true, 1.
    tls = str(data.get("tls") or "").strip().lower()
    header_host = str(data.get("host") or "").strip()
    path = str(data.get("path") or "").strip()
    stream: dict = {
        "network": net,
        "security": "tls" if tls in ("tls", "reality", "true", "1") else "none",
    }
    if stream["security"] == "tls":
        tls_settings = {
            "serverName": (str(data.get("sni") or "").strip()
                           or header_host or host),
            "fingerprint": str(data.get("fp") or "chrome"),
        }
        alpn = _alpn_values(data.get("alpn"))
        if alpn:
            tls_settings["alpn"] = alpn
        stream["tlsSettings"] = tls_settings
    if net == "ws":
        ws: dict = {"path": path or "/"}
        if header_host:
            ws["headers"] = {"Host": header_host}
        stream["wsSettings"] = ws
    elif net == "grpc":
        stream["grpcSettings"] = {"serviceName": path}
    elif net == "kcp":
        stream["kcpSettings"] = {
            "header": {"type": str(data.get("type") or "none")}}

    try:
        alter_id = int(str(data.get("aid") or 0))
    except ValueError:
        alter_id = 0
    outbound = {
        "tag": "proxy",
        "protocol": "vmess",
        "settings": {
            "vnext": [{
                "address": host,
                "port": port,
                "users": [{
                    "id": user_id,
                    "alterId": alter_id,
                    "security": str(data.get("scy") or "auto"),
                }],
            }]
        },
        "streamSettings": stream,
    }
    return {
        "name": str(data.get("ps") or "").strip() or host,
        "host": host,
        "port": port,
        "outbound": outbound,
        "link": link,
    }


def parse_trojan(link: str) -> dict:
    """Разбирает ``trojan://`` в описание сервера и outbound."""
    parts = urllib.parse.urlsplit(link.strip())
    query = dict(urllib.parse.parse_qsl(parts.query))
    try:
        port = int(parts.port or 443)
    except ValueError:
        raise ValueError("trojan: неверный порт") from None
    host = parts.hostname or ""
    password = urllib.parse.unquote(parts.username or "")
    if not host or not password:
        raise ValueError("trojan: в ссылке нет адреса или пароля")

    net = query.get("type") or "tcp"
    security = query.get("security") or "tls"
    stream: dict = {"network": net, "security": security}
    if security == "reality":
        stream["realitySettings"] = {
            "serverName": query.get("sni", ""),
            "fingerprint": query.get("fp", "chrome"),
            "publicKey": query.get("pbk", ""),
            "shortId": query.get("sid", ""),
        }
    elif security == "tls":
        tls_settings = {
            "serverName": query.get("sni") or host,
            "fingerprint": query.get("fp", "chrome"),
        }
        alpn = _alpn_values(query.get("alpn"))
        if alpn:
            tls_settings["alpn"] = alpn
        stream["tlsSettings"] = tls_settings
    if net == "ws":
        ws: dict = {"path": query.get("path") or "/"}
        if query.get("host"):
            ws["headers"] = {"Host": query["host"]}
        stream["wsSettings"] = ws
    elif net == "grpc":
        stream["grpcSettings"] = {
            "serviceName": query.get("serviceName") or query.get("path", "")}

    server: dict = {"address": host, "port": port, "password": password}
    flow = query.get("flow", "")
    if flow:
        server["flow"] = flow
    outbound = {
        "tag": "proxy",
        "protocol": "trojan",
        "settings": {"servers": [server]},
        "streamSettings": stream,
    }
    name = urllib.parse.unquote(parts.fragment or "").strip() or host
    return {"name": name, "host": host, "port": port,
            "outbound": outbound, "link": link}


def _ss_credentials(userinfo: str) -> tuple[str, str] | None:
    """Метод и пароль Shadowsocks: открытым текстом или base64."""
    value = urllib.parse.unquote(userinfo)
    if ":" not in value:
        value = _b64_text(value)
    if ":" not in value:
        return None
    method, password = value.split(":", 1)
    method = method.strip()
    if not method or not password:
        return None
    return method, password


#: Имя плагина как в ссылке → как его называет ядро Xray.
_SS_PLUGINS = {"obfs-local": "obfs", "v2ray-plugin": "v2ray-plugin"}


def _ss_plugin(raw: str) -> tuple[str, str] | None:
    """Плагин Shadowsocks из ``plugin=``: имя для Xray и строка опций.

    ``obfs-local;obfs=http;obfs-host=x`` → ``("obfs", "obfs=http;host=x")``.
    Неизвестное имя — ошибка, а не тихий дроп: иначе сервер поднялся бы
    без транспорта и молча не работал.
    """
    pieces = [item.strip() for item in str(raw or "").split(";") if item.strip()]
    if not pieces:
        return None
    source = pieces[0]
    name = _SS_PLUGINS.get(source)
    if name is None:
        raise ValueError(f"неподдерживаемый плагин Shadowsocks: {source}")
    options: list[str] = []
    for piece in pieces[1:]:
        key, sep, value = piece.partition("=")
        key = key.strip()
        if not key:
            continue
        if key == "obfs-host":
            key = "host"
        options.append(f"{key}={value.strip()}" if sep else key)
    return name, ";".join(options)


def parse_ss(link: str) -> dict:
    """Разбирает ``ss://`` в обоих видах: base64(метод:пароль)@хост и base64(всё).

    SIP002 держит ``plugin=`` в query после адреса; в виде «целиком base64»
    query находится внутри закодированного тела.
    """
    text = link.strip()
    body = text.split("://", 1)[1] if "://" in text else text
    name = ""
    if "#" in body:
        body, fragment = body.split("#", 1)
        name = urllib.parse.unquote(fragment).strip()
    body = body.strip()
    if not body:
        raise ValueError("ss: пустая ссылка")
    query_text = ""
    if "@" in body:
        if "?" in body:
            body, query_text = body.split("?", 1)
        userinfo, location = body.rsplit("@", 1)
        # Хвостовой «/» бывает у SIP002-ссылок; base64 так обрезать нельзя:
        # «/» — допустимый символ алфавита, и rstrip испортил бы тело.
        location = location.rstrip("/")
    else:
        decoded = _b64_text(body)
        if "@" not in decoded:
            raise ValueError("ss: ссылка не декодируется")
        if "#" in decoded:
            decoded, inner_name = decoded.split("#", 1)
            name = name or urllib.parse.unquote(inner_name).strip()
        if "?" in decoded:
            decoded, query_text = decoded.split("?", 1)
        userinfo, location = decoded.rsplit("@", 1)
    credentials = _ss_credentials(userinfo)
    if credentials is None:
        raise ValueError("ss: в ссылке нет метода и пароля")
    method, password = credentials
    address = urllib.parse.urlsplit("//" + location)
    try:
        port = int(address.port or 8388)
    except ValueError:
        raise ValueError("ss: неверный порт") from None
    host = address.hostname or ""
    if not host:
        raise ValueError("ss: в ссылке нет адреса сервера")
    params = dict(urllib.parse.parse_qsl(query_text))
    plugin = _ss_plugin(params.get("plugin", ""))
    server: dict = {"address": host, "port": port,
                    "method": method, "password": password}
    if plugin is not None:
        server["plugin"], server["pluginOpts"] = plugin
    outbound = {
        "tag": "proxy",
        "protocol": "shadowsocks",
        "settings": {"servers": [server]},
    }
    return {"name": name or host, "host": host, "port": port,
            "outbound": outbound, "link": link}


def parse_link(link: str) -> dict:
    """Разбирает ссылку любого поддерживаемого протокола.

    Схему называем в ошибке, но саму ссылку не печатаем: в ней пароль/id.
    """
    text = (link or "").strip()
    scheme = text.split("://", 1)[0].strip().lower() if "://" in text else ""
    if scheme == "vless":
        return parse_vless(text)
    if scheme == "vmess":
        return parse_vmess(text)
    if scheme == "trojan":
        return parse_trojan(text)
    if scheme == "ss":
        return parse_ss(text)
    raise ValueError("неподдерживаемая ссылка: нужен vless, vmess, trojan или ss")


def probe_server(server: dict, timeout: float = 5.0) -> int:
    """TCP-доступность сервера. Возвращает задержку в мс или -1.

    Это только быстрый первичный фильтр для ранжирования: открытый порт не
    значит, что REALITY-хендшейк проходит и что трафик течёт. Финальное
    «жив» даёт глубокая проверка ``verify`` (передача 128 КБ через туннель).
    """
    started = time.perf_counter()
    try:
        with socket.create_connection((server["host"], server["port"]), timeout=timeout):
            return round((time.perf_counter() - started) * 1000)
    except OSError:
        return -1


_RU_FLAG = "\U0001F1F7\U0001F1FA"  # 🇷🇺
#: Подстроки в имени сервера. «рф» — только как часть имени, не где угодно:
#: имя пишет владелец подписки, и «Россия»/«Russia» там встречаются целиком.
_RU_NAME_MARKERS = ("росси", "russia", "рф")


def is_russian_server(server: dict | None) -> bool:
    """Российский ли сервер: флаг/имя или домен ``.ru``/``ru-…``.

    Нужен, чтобы автопереключение не уводило трафик на РФ-шлюз: заблокированное
    через него не откроется. ``ru`` в домене считается только отдельной меткой
    (TLD) или началом хоста ``ru-``, иначе «brussels» попал бы в РФ.
    """
    if not isinstance(server, dict):
        return False
    name = str(server.get("name") or "")
    if _RU_FLAG in name or any(marker in name.lower() for marker in _RU_NAME_MARKERS):
        return True
    host = str(server.get("host") or "").strip().lower().rstrip(".")
    if not host:
        return False
    if host == "ru" or host.endswith(".ru"):
        return True
    return host.startswith("ru-")


def rank_servers(links: list[str], limit: int | None = None,
                 time_budget: float = SEARCH_BUDGET) -> list[dict]:
    """Разбирает ссылки и сортирует серверы по доступности и задержке.

    Общее время проверки ограничено ``time_budget``: проба каждого сервера
    укладывается в остаток бюджета, а когда он вышел — осмотр обрывается.
    Иначе сорок серверов по пять секунд держали бы _LOCK двести секунд.
    """
    servers = []
    deadline = time.monotonic() + max(0.0, time_budget)
    for link in links:
        remaining = deadline - time.monotonic()
        if remaining < 0.5:
            break
        try:
            server = parse_link(link)
        except Exception:  # noqa: BLE001
            continue
        latency = probe_server(server, timeout=min(PROBE_TIMEOUT, remaining))
        server["latency"] = latency
        servers.append(server)
    alive = [s for s in servers
             if s["latency"] >= 0 and not is_russian_server(s)]
    alive.sort(key=lambda s: s["latency"])
    if limit:
        alive = alive[:limit]
    return alive


def pick_server(links: list[str] | None = None,
                time_budget: float = SEARCH_BUDGET) -> dict | None:
    """Возвращает самый быстрый из доступных зарубежных серверов.

    Без явного списка берёт свои конфиги и подписку (``collect_links``).
    Российские серверы ``rank_servers`` уже отбросил: пустой результат здесь
    значит «зарубежных нет», а не «подставим РФ молча».
    """
    links = links if links is not None else collect_links()
    alive = rank_servers(links, time_budget=time_budget)
    return alive[0] if alive else None


def pick_foreign_server(cfg: dict | None = None) -> dict | None:
    """Самый быстрый зарубежный сервер из кэша — без сетевых проб.

    Кэш ``cached_servers`` уже хранит задержки прошлого сканирования. Гонять
    сорок серверов в UI-потоке нельзя: это держало бы ``_LOCK`` минутами.
    Нет кэша, нет живых или только российские — ``None``: подставлять РФ
    молча нельзя, вызывающий решает сам (в TUN это лишь запись в журнал).
    """
    best: dict | None = None
    best_latency = 0.0
    for row in cached_servers():
        if is_russian_server(row):
            continue
        try:
            latency = float(row.get("latency"))
        except (TypeError, ValueError):
            continue
        if latency < 0 or (best is not None and latency >= best_latency):
            continue
        link = str(row.get("link") or "")
        if not link:
            continue
        try:
            server = parse_link(link)
        except Exception:  # noqa: BLE001
            continue
        if is_russian_server(server):
            continue
        server["latency"] = int(latency)
        best, best_latency = server, latency
    return best


# ---- конфиг и запуск ------------------------------------------------------


def _config_route_lists(cfg: dict, extra_domains: list[str] | None) -> tuple[list[str], list[str]]:
    """Домены из конфига с учётом deprecated-ключей.

    Если ``xray_routes`` уже есть (даже пустой), старые
    ``xray_extra_domains``/``xray_direct_domains`` полностью игнорируются,
    чтобы удалённые в настройках правила не воскресали.
    """
    has_routes = isinstance((cfg or {}).get("xray_routes"), dict)
    if extra_domains is not None:
        extra = list(extra_domains)
    else:
        extra = [] if has_routes else list((cfg or {}).get("xray_extra_domains") or [])
    legacy_direct = [] if has_routes else list((cfg or {}).get("xray_direct_domains") or [])
    return [d for d in extra if d], [d for d in legacy_direct if d]


class BuiltConfig(dict):
    """Конфиг Xray вместе с итогами сборки.

    Обычный ``dict`` (``json.dumps`` и индексация работают как раньше), у
    которого есть ``warnings``. ``build_config`` остаётся чистой функцией: в
    журнал она не пишет, предупреждения возвращает вызывающему.
    """

    def __init__(self, *args, warnings: list[str] | None = None, **kwargs):
        super().__init__(*args, **kwargs)
        self.warnings: list[str] = list(warnings or [])


def _server_identity(server: dict) -> str:
    """Чем один сервер отличается от другого: ссылка, иначе адрес с портом."""
    server = server or {}
    link = str(server.get("link") or "").strip()
    if link:
        return link
    return f"{server.get('host') or ''}:{server.get('port') or 0}"


def _server_tag(server: dict) -> str:
    """Устойчивый тег outbound: имя слагами плюс хеш опознания сервера.

    Хеш берётся от ссылки (или адреса), а не от порядка правил: тег не
    меняется, когда правила добавляют, удаляют или переставляют.
    """
    server = server or {}

    def slugify(value: str) -> str:
        return re.sub(r"[^0-9a-zA-Z._-]+", "-", str(value or "")).strip("-.").lower()[:24]

    slug = slugify(server.get("name") or "")
    if not any(ch.isalpha() for ch in slug):
        # Кириллическое имя схлопывается в цифры/дефисы: берём хост, он ASCII.
        slug = slugify(server.get("host") or "") or slug
    digest = hashlib.sha1(_server_identity(server).encode("utf-8")).hexdigest()[:6]
    return f"proxy-{slug or 'server'}-{digest}"


def _find_server(name: str, servers: list[dict]) -> dict | None:
    """Сервер из списка по имени: точное совпадение, затем без регистра."""
    wanted = str(name or "").strip()
    if not wanted:
        return None
    rows = [row for row in (servers or []) if isinstance(row, dict)]
    for row in rows:
        if str(row.get("name") or "").strip() == wanted:
            return row
    lowered = wanted.casefold()
    for row in rows:
        if str(row.get("name") or "").strip().casefold() == lowered:
            return row
    return None


def _server_outbound(row: dict) -> dict | None:
    """Outbound сервера из строки списка: готовый или разобранный из ссылки."""
    outbound = (row or {}).get("outbound")
    if isinstance(outbound, dict) and outbound:
        return dict(outbound)
    link = str((row or {}).get("link") or "").strip()
    if not link:
        return None
    try:
        parsed = parse_link(link)
    except (ValueError, KeyError, TypeError):
        # Битая ссылка в кеше серверов — не повод не поднять прокси.
        return None
    outbound = parsed.get("outbound")
    return dict(outbound) if isinstance(outbound, dict) else None


def _proxy_targets(rules: dict[str, dict], current: dict,
                   servers: list[dict] | None
                   ) -> tuple[dict[str, str], dict[str, dict], list[str]]:
    """Куда вести proxy-правила с указанным сервером.

    Возвращает ``(тег по домену, лишние outbounds по тегу, предупреждения)``.
    Правила без сервера и правила с текущим сервером сюда не попадают: их
    ведёт обычный тег ``proxy`` — ровно как до появления схемы v2. Один
    сервер на несколько правил даёт один outbound: ключ — опознание сервера.
    """
    wanted = [(domain, str(info.get("server") or "").strip())
              for domain, info in (rules or {}).items()
              if info.get("route") == "proxy" and info.get("server")]
    if not wanted:
        return {}, {}, []
    rows = servers if servers is not None else cached_servers()
    current_identity = _server_identity(current)
    tags: dict[str, str] = {}
    outbounds: dict[str, dict] = {}
    warnings: list[str] = []
    resolved: dict[str, dict | None] = {}
    for domain, name in wanted:
        if name not in resolved:
            resolved[name] = _find_server(name, rows)
        row = resolved[name]
        outbound = _server_outbound(row) if row is not None else None
        if row is None or outbound is None:
            warnings.append(
                f"правило {domain}: сервер «{name}» не найден — веду через текущий")
            continue
        if _server_identity(row) == current_identity:
            continue
        tag = _server_tag(row)
        tags[domain] = tag
        if tag not in outbounds:
            outbound["tag"] = tag
            outbounds[tag] = outbound
    return tags, outbounds, warnings


#: Что уже предупреждали и когда: одна запись в час, чтобы сборка конфига при
#: каждом запуске не засоряла журнал.
_WARNED: dict[str, float] = {}
_WARN_INTERVAL = 3600.0
#: Предел записей: ключ — причина, но если в неё попадает меняющееся имя,
#: словарь иначе копил бы их вечно. Вытесняем самые давние.
_WARNED_LIMIT = 200


def _warn_once(key: str, text: str) -> None:
    """Пишет предупреждение в журнал не чаще раза в час."""
    now = time.time()
    last = _WARNED.get(key)
    if last is not None and now - last < _WARN_INTERVAL:
        return
    _WARNED[key] = now
    while len(_WARNED) > _WARNED_LIMIT:
        _WARNED.pop(next(iter(_WARNED)))
    try:
        activity.log(text, kind="warn")
    except OSError:
        # Журнал — не причина не поднимать прокси.
        pass


def _dns_section(server_host: str = "", hosts: dict | None = None,
                 direct_domains: list[str] | None = None) -> dict:
    """DNS-секция Xray: DoH для внешнего мира, direct — через 77.88.8.8.

    ``hosts`` — bootstrap-IP сервера (``{имя: [ip]}``), полученные до старта
    туннеля. Без них Xray резолвил бы адрес прокси через DoH, который сам
    уходит в прокси, — цикл. Если bootstrap не удался, домен сервера всё
    равно добавляется к российскому (прямому) резолверу.

    ``direct_domains`` — домены, которые маршрутизируются напрямую. Их DNS
    тоже идёт к прямому 77.88.8.8, а не в туннельный DoH: при мёртвом сервере
    иначе перестали бы резолвиться прямые сайты (и DNS утекал бы в туннель).
    """
    hosts_map: dict[str, list[str]] = {}
    for host, values in (hosts or {}).items():
        name = str(host or "").strip()
        ips = [str(ip).strip() for ip in (values or []) if str(ip).strip()]
        if name and ips:
            hosts_map[name] = ips
    ru_domains = ["geosite:category-ru", "geosite:private"]
    for domain in _normalise_domains(direct_domains):
        # DNS-секция понимает domain/full/geosite; ext/regexp — нет.
        if domain.startswith(("ext:", "regexp:", "keyword:")):
            continue
        rule = _domain_rule(domain)
        if rule and rule not in ru_domains:
            ru_domains.append(rule)
    server_host = str(server_host or "").strip()
    if (server_host and not _is_ip_like(server_host)
            and server_host not in hosts_map):
        ru_domains.append(f"domain:{server_host}")
    section: dict = {
        "servers": [{"address": DNS_RU_SERVER, "domains": ru_domains}]
        + [{"address": address} for address in DNS_DOH_SERVERS],
        "queryStrategy": "UseIPv4",
    }
    if hosts_map:
        section["hosts"] = hosts_map
    return section


def build_config(server: dict, port: int, extra_domains: list[str] | None = None,
                 stream_via_proxy: bool = False,
                 direct_domains: list[str] | None = None,
                 user_routes: dict | None = None,
                 blocked_rule: str | None = None,
                 routing_mode: str = "blocked",
                 servers: list[dict] | None = None,
                 current_server: dict | None = None,
                 dns_hosts: dict | None = None,
                 priority_proxy_domains: list[str] | None = None,
                 droute_port: int = 10819,
                 discord_via_proxy: bool = False,
                 discord_via: str = "zapret",
                 stream_fallback: bool = False,
                 game_via_proxy: bool = False,
                 tun_enabled: bool = False,
                 xray_stats_port: int = 10085) -> dict:
    """Конфиг Xray: локальный прокси + маршрутизация.

    Маршрут по умолчанию задаёт **первый outbound** — catch-all правила в
    ``routing.rules`` нет. Режим ``routing_mode``:

    * ``blocked`` — ``direct`` первым: через сервер идёт только перечисленное;
    * ``all`` — сервер первым: через прокси идёт всё, что не поймано явными
      правилами (РФ, ``private`` и пользовательские ``direct`` остаются
      напрямую выше по списку правил).

    Порядок правил:
    1) пользовательские direct, 2) пользовательские proxy, 3) audit direct
    (только вне ``all``), 4) proxy-оверрайды сервисов и аудита,
    5) YouTube/Discord напрямую (если не резервный режим и не ``all``),
    6) встроенный список заблокированных ``blocked_rule`` через прокси,
    7) IP-подсети Telegram (``geoip:telegram``) через прокси — выше РФ,
    8) РФ/private напрямую.

    ``stream_via_proxy`` уводит в прокси только YouTube, ``discord_via_proxy`` —
    только Discord. ``stream_fallback`` — резервный режим (zapret не работает):
    тогда в прокси идут обе группы. ``game_via_proxy`` — игровой режим: inbound
    ``droute`` идёт в прокси безусловно (игра WARNO подменяет ``version.dll``,
    чтобы её TCP+UDP шли через SOCKS). ``tun_enabled`` — полный туннель: DNS
    из TUN (порт 53) уходит в outbound ``dns``, то есть в DoH-секцию Xray, а
    не прямым UDP-запросом мимо VPN.

    Preset перебивает РФ-direct (среди заблокированных есть российские
    домены), но пользовательские правила и YouTube/Discord остаются выше.

    Правила ``user_routes`` читаются обеих схем: v1 (строка) и v2 (объект с
    ``server``). Правило proxy со своим сервером получает отдельный outbound
    с устойчивым тегом, и правило указывает на него. Правила без сервера, с
    текущим сервером и с неизвестным сервером идут через ``proxy`` — как
    раньше. ``servers`` — список серверов (по умолчанию ``cached_servers()``),
    ``current_server`` — поднятый сейчас (по умолчанию ``server``).
    ``dns_hosts`` — bootstrap-IP домена сервера для ``dns.hosts``: так адрес
    прокси известен без запроса через сам туннель.
    Неизвестный сервер попадает в ``BuiltConfig.warnings``, а не в журнал:
    писать их — дело вызывающего.
    """
    from . import routes

    mode = config.normalise_routing_mode(routing_mode)
    if tun_enabled:
        # Полный туннель: маршрут по умолчанию обязан быть proxy. В режиме
        # blocked первый outbound — direct, и под TUN (0.0.0.0/0) собственный
        # direct-выход Xray снова попадает в перехват и зацикливается.
        mode = "all"

    rules_map = routes.normalise_routes(user_routes or {})
    user_direct = [name for name, info in rules_map.items()
                   if info["route"] == "direct"]
    user_proxy = [name for name, info in rules_map.items()
                  if info["route"] == "proxy"]
    if tun_enabled:
        # Пользовательские direct-правила под TUN тоже зациклились бы —
        # в полном туннеле всё, кроме private, идёт через proxy.
        user_direct = []
    # «Через кого» для proxy-правил со своим сервером: тег по домену плюс
    # отдельные outbounds. Пусто — всё через текущий сервер, как раньше.
    proxy_tags, extra_outbounds, warnings = _proxy_targets(
        rules_map, current_server or server, servers)

    proxy_domains = list(PROXY_DOMAINS)
    # YouTube и Discord решаются своими флагами: включённый YouTube не должен
    # утягивать за собой Discord. Резервный режим отправляет в прокси обе группы.
    # ``discord_via="zapret"`` сильнее эскалации: застрявший в overrides
    # discord→proxy иначе снова утащил бы голос в туннель.
    discord_zapret = config.normalise_discord_via(discord_via) == "zapret"
    if discord_zapret:
        def _not_discord(entry: str) -> bool:
            name = _normalise_domains([entry])
            return not name or name[0] not in DISCORD_GROUP

        extra_domains = [d for d in (extra_domains or []) if _not_discord(d)]
        priority_proxy_domains = [d for d in (priority_proxy_domains or [])
                                  if _not_discord(d)]
    youtube_proxied = bool(stream_via_proxy or stream_fallback)
    discord_proxied = bool(discord_via_proxy or stream_fallback
                           or not discord_zapret)
    game_proxied = bool(game_via_proxy)
    if youtube_proxied:
        proxy_domains += YOUTUBE_STREAM_DOMAINS
    if discord_proxied:
        proxy_domains += DISCORD_STREAM_DOMAINS
    proxy_domains += [d for d in (extra_domains or []) if d]
    user_direct_set = set(user_direct)
    user_proxy_set = set(user_proxy)
    audit_direct = [
        d for d in _normalise_domains(direct_domains)
        if d not in user_direct_set and d not in user_proxy_set
    ]
    if mode == "all":
        # В режиме "all" прямой маршрут аудита уводит трафик мимо VPN. Файл
        # мог остаться от сессии в "blocked", поэтому защищаемся здесь, а не
        # только при записи. Пользовательские direct выше — это осознанный
        # выбор, их не трогаем.
        audit_direct = []
    audit_direct_set = set(audit_direct)
    stream_direct = []
    if mode != "all":
        # В режиме "all" YouTube/Discord не исключение: иначе «всё, кроме РФ»
        # оставляло бы их на прямом канале мимо VPN.
        direct_stream = []
        if not youtube_proxied:
            direct_stream += YOUTUBE_STREAM_DOMAINS
        if not discord_proxied:
            direct_stream += DISCORD_STREAM_DOMAINS
        stream_direct = [
            d for d in _normalise_domains(direct_stream)
            if d not in user_direct_set and d not in user_proxy_set
            and d not in audit_direct_set
        ]
    proxy_keys = [
        d for d in _normalise_domains(proxy_domains)
        if d not in user_direct_set and d not in user_proxy_set
        and d not in audit_direct_set
    ]
    # Оверрайды аудита/эскалации (routes.proxy_domains) должны срабатывать
    # раньше stream_direct, иначе youtube→proxy — no-op. Но их нельзя ставить
    # выше РФ-правил как весь proxy-список: российские сайты обязаны остаться
    # напрямую. Поэтому приоритетное подмножество вынимается из proxy_keys.
    priority_keys = [
        d for d in _normalise_domains(priority_proxy_domains or [])
        if d not in user_direct_set and d not in user_proxy_set
        and d not in audit_direct_set
    ]
    priority_set = set(priority_keys)
    if priority_set:
        proxy_keys = [d for d in proxy_keys if d not in priority_set]
    rules = [{
        # Droute (Discord/игра) — отдельный SOCKS-inbound. При выключенном
        # пользователем zapret его TCP+UDP идут в туннель, иначе напрямую.
        # В резервном режиме — тоже в туннель, как и доменный маршрут Discord.
        # Игровой режим WARNO не ждёт zapret: в прокси всегда.
        "type": "field", "inboundTag": ["droute"],
        "outboundTag": "proxy" if (discord_proxied or game_proxied) else "direct",
    }, {
        # Проверка живости качает с VERIFY_HOST через локальный прокси. В
        # обычном режиме маршрут по умолчанию — direct, и без этого правила
        # verify мерил бы прямой канал (и врал). В TUN правило лишь дублирует
        # default proxy, но гарантирует тот же путь при смене списков.
        "type": "field", "outboundTag": "proxy",
        "domain": [_domain_rule(VERIFY_HOST)],
    }]
    if not tun_enabled:
        # Bot API Telegram не должен уходить напрямую даже если попал в
        # direct-списки (аудит/пользователь): health и бот тогда получают
        # TimeoutError. В TUN это дублировало бы default proxy.
        rules.append({
            "type": "field", "outboundTag": "proxy",
            "domain": ["domain:api.telegram.org"],
        })
    if tun_enabled:
        # В TUN UDP-сессии через SOCKS душат сокеты (WSAENOBUFS), а DNS —
        # самый частый источник. Отвечаем на любые запросы :53 внутри Xray
        # его же DoH-апстримами, не гоняя UDP через tun2socks.
        rules.insert(0, {
            "type": "field", "port": "53", "outboundTag": "dns",
        })
    if user_direct:
        rules.append({
            "type": "field", "outboundTag": "direct",
            "domain": [_domain_rule(d) for d in user_direct],
        })
    if user_proxy:
        groups: dict[str, list[str]] = {}
        for name in user_proxy:
            groups.setdefault(proxy_tags.get(name, "proxy"), []).append(name)
        # "proxy" первым: он и стоял здесь до схемы v2, приоритет не меняется.
        for tag in sorted(groups, key=lambda item: (item != "proxy", item)):
            rules.append({
                "type": "field", "outboundTag": tag,
                "domain": [_domain_rule(d) for d in groups[tag]],
            })
    if audit_direct:
        rules.append({
            "type": "field", "outboundTag": "direct",
            "domain": [_domain_rule(d) for d in audit_direct],
        })
    # Оверрайды «через VPN» — выше stream_direct: иначе запись
    # youtube→proxy была бы no-op, потому что direct-правило с
    # geosite:youtube/domain:youtube.com сработало бы первым.
    if priority_keys:
        rules.append({
            "type": "field", "outboundTag": "proxy",
            "domain": [_domain_rule(d) for d in priority_keys],
        })
    if stream_direct:
        # YouTube и Discord закрывает zapret — мимо VPN.
        rules.append({
            "type": "field", "outboundTag": "direct",
            "domain": [_domain_rule(d) for d in stream_direct],
        })
    if blocked_rule:
        # Встроенный список Re:filter — через VPN; выше стоят свои правила,
        # YouTube/Discord и аудит direct.
        rules.append({
            "type": "field", "outboundTag": "proxy",
            "domain": [str(blocked_rule)],
        })
    rules.append({
        # Telegram Desktop в MTProto ходит на IP дата-центров без домена,
        # поэтому доменные правила (в том числе geosite:telegram) его не ловят
        # и трафик уходит в direct, где DPI рвёт соединение. Правило по IP
        # обязано стоять выше geoip:ru: часть подсетей Telegram — российские.
        "type": "field", "outboundTag": "proxy",
        "ip": ["geoip:telegram"],
    })
    if tun_enabled:
        # Полный туннель: напрямую оставляем ТОЛЬКО приватные адреса (LAN,
        # loopback). Российские ресурсы идут через VPN — иначе их direct-выход
        # снова попадёт в перехват TUN и зациклится.
        rules += [
            {"type": "field", "outboundTag": "direct",
             "domain": ["geosite:private"]},
            {"type": "field", "outboundTag": "direct",
             "ip": ["geoip:private"]},
        ]
    else:
        rules += [
            # Российские сервисы и локальная сеть — всегда напрямую.
            {"type": "field", "outboundTag": "direct",
             "domain": ["geosite:category-ru", "geosite:private"]},
            {"type": "field", "outboundTag": "direct",
             "ip": ["geoip:ru", "geoip:private"]},
        ]
    # Общий proxy-список: встроенные домены, доп. домены и аудит. Стоит после
    # РФ-правил (как и раньше), приоритетные оверрайды уже ушли выше.
    rules.append({
        "type": "field", "outboundTag": "proxy",
        "domain": [_domain_rule(d) for d in proxy_keys],
    })
    # DoH-серверы по IP — в туннель. Правило последнее: доменные правила выше
    # его не задевают, а bootstrap-IP сервера лежит в ``dns.hosts``.
    if DOH_IPS:
        rules.append({
            "type": "field", "outboundTag": "proxy",
            "ip": list(DOH_IPS),
        })
    # Если сервис уже уведён через VPN приоритетным оверрайдом, его DNS тоже
    # должен идти через DoH, а не к прямому 77.88.8.8. Иначе direct-DNS
    # остаётся в списке из stream_direct и противоречит маршруту.
    dns_excluded = set(priority_set)
    if priority_set:
        for service, domains in routes.SERVICE_DOMAINS.items():
            if any(domain in priority_set for domain in domains):
                dns_excluded.add(f"geosite:{service}")
    dns_direct = [
        d for d in (user_direct + audit_direct + stream_direct)
        if d not in dns_excluded
    ]
    # API-инбаунд (StatsService) обязан уходить в собственный outbound ``api``:
    # это служебный обработчик Xray, а не прокси-маршрут. Правило ставим первым
    # — оно ловит только inboundTag "api" и остальные правила не задевает.
    try:
        stats_port = int(xray_stats_port or 10085)
    except (TypeError, ValueError):
        stats_port = 10085
    rules.insert(0, {
        "type": "field", "inboundTag": ["api"], "outboundTag": "api",
    })
    built = {
        "log": {"loglevel": "warning", "access": "none"},
        # Счётчики трафика для StatsService: без них xray api statsquery
        # возвращает пустой список, и скорость VPN считать не из чего.
        "stats": {},
        "policy": {
            "levels": {"0": {
                "statsUserUplink": True, "statsUserDownlink": True}},
            "system": {
                "statsInboundUplink": True, "statsInboundDownlink": True},
        },
        "api": {"tag": "api", "services": ["StatsService"]},
        "dns": _dns_section(str(server.get("host") or ""), dns_hosts,
                            dns_direct),
        "inbounds": [{
            # Служебный inbound API: только loopback, порт из конфига
            # (``xray_stats_port``). Через него xray api statsquery читает
            # накопительные счётчики трафика.
            "tag": "api",
            "listen": "127.0.0.1",
            "port": stats_port,
            "protocol": "dokodemo-door",
            "settings": {"address": "127.0.0.1"},
        }, {
            "tag": "in",
            "listen": "127.0.0.1",
            "port": int(port),
            "protocol": "mixed",          # SOCKS и HTTP на одном порту
            "settings": {"udp": True, "auth": "noauth"},
            "sniffing": {"enabled": True, "destOverride": ["http", "tls"]},
        }, {
            # Отдельный SOCKS для Droute: только локально, TCP+UDP.
            "tag": "droute",
            "listen": "127.0.0.1",
            "port": int(droute_port),
            "protocol": "socks",
            "settings": {"auth": "noauth", "udp": True},
        }],
        # ВАЖНО: первый outbound — маршрут по умолчанию. В "blocked" это
        # `direct`, в "all" — сервер: явные правила выше в списке всё равно
        # отправляют РФ/private и пользовательские direct напрямую.
        "outbounds": _ordered_outbounds(
            server, mode,
            [extra_outbounds[tag] for tag in sorted(extra_outbounds)])
        + ([{"tag": "dns", "protocol": "dns",
             "settings": {"nonIPQuery": "drop"}}] if tun_enabled else []),
        "routing": {
            # В TUN — AsIs: Xray не резолвит сам по IP, DNS приложений
            # перехватывает правило :53 → dns и отвечает DoH-апстримами.
            "domainStrategy": "AsIs" if tun_enabled else "IPIfNonMatch",
            "rules": rules,
        },
    }
    # В полном туннеле DNS приложений (UDP 53 на любой адрес) отвечает
    # outbound `dns` через DoH (1.1.1.1, dns.google из dns.servers), а не
    # UDP-сессии через SOCKS: те душили сокеты (WSAENOBUFS) и давали
    # «client handshake: EOF». Системный DNS адаптера при этом не важен.
    return BuiltConfig(built, warnings=warnings)


def _ordered_outbounds(server: dict, mode: str,
                       extra: list[dict] | None = None) -> list[dict]:
    """Outbounds с маршрутом по умолчанию первым (catch-all правила нет).

    ``extra`` — серверы из правил «домен → свой сервер»: они идут после
    текущего и до ``block``, поэтому первый outbound остаётся маршрутом по
    умолчанию, а порядок direct/прочего не меняется.
    """
    direct = {"tag": "direct", "protocol": "freedom"}
    proxy = server["outbound"]
    order = [proxy, direct] if mode == "all" else [direct, proxy]
    return order + list(extra or []) + [
        {"tag": "block", "protocol": "blackhole"}]


def _normalise_domains(values: list[str] | None) -> list[str]:
    """Чистые домены без повторов; служебные префиксы Xray сохраняются."""
    from . import routes

    seen: set[str] = set()
    result: list[str] = []
    for value in values or []:
        key = routes.clean_domain(value)
        if not key or key in seen:
            continue
        seen.add(key)
        result.append(key)
    return result


def _domain_rule(domain: str) -> str:
    """Правило Xray для домена: голое имя получает префикс ``domain:``."""
    text = str(domain or "").strip()
    if not text:
        return ""
    if ":" in text and text.split(":", 1)[0] in (
        "domain", "geosite", "geoip", "full", "regexp", "keyword", "ext"
    ):
        return text
    return f"domain:{text}"


def config_path() -> Path:
    return config.config_dir() / "xray-config.json"


def has_rule(outbound: str = "proxy", ip: str = "geoip:telegram") -> bool:
    """Есть ли в сгенерированном конфиге правило ``ip`` через ``outbound``.

    Проверяется именно файл, с которым запущено ядро: правило Telegram по IP
    (``geoip:telegram``) не видно по доменным спискам, а конфиг мог быть
    собран до его появления.
    """
    try:
        data = json.loads(config_path().read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return False
    routing = data.get("routing") if isinstance(data, dict) else None
    rules = (routing or {}).get("rules") if isinstance(routing, dict) else None
    for rule in rules or []:
        if not isinstance(rule, dict) or rule.get("outboundTag") != outbound:
            continue
        ips = rule.get("ip") or []
        if isinstance(ips, str):
            ips = [ips]
        if ip in ips:
            return True
    return False


def state_path() -> Path:
    return config.config_dir() / "xray-state.json"


def _process_cmdline(proc) -> str:
    try:
        return " ".join(proc.info.get("cmdline") or [])
    except Exception:  # noqa: BLE001
        return ""


def find_process():
    """Находит наш процесс Xray — даже запущенный другим экземпляром."""
    process = RUNNING.get("process")
    if process is not None and process.poll() is None:
        return process
    target = str(config_path()).lower()
    try:
        import psutil

        for proc in psutil.process_iter(["name", "cmdline"]):
            if (proc.info.get("name") or "").lower() != "xray.exe":
                continue
            if target in _process_cmdline(proc).lower():
                return proc
    except Exception:  # noqa: BLE001
        pass
    return None


def is_running() -> bool:
    return find_process() is not None


def _save_state(server: dict, port: int, stream: bool = False,
                routing_mode: str = "blocked", youtube_proxy: bool | None = None,
                discord_proxy: bool | None = None) -> None:
    stream = bool(stream)
    config.atomic_write(state_path(), json.dumps({
        "name": server.get("name", ""),
        "host": server.get("host", ""),
        "latency": server.get("latency", -1),
        "port": port,
        "since": time.time(),
        "stream": stream,
        # Фактический маршрут каждой группы: по нему health и обход системного
        # прокси отличают «YouTube через VPN» от «обе группы через VPN».
        "youtube_proxy": stream if youtube_proxy is None else bool(youtube_proxy),
        "discord_proxy": stream if discord_proxy is None else bool(discord_proxy),
        # Фактический режим, на котором поднято ядро: конфиг может
        # измениться уже после запуска, а status() должен не врать.
        "routing_mode": config.normalise_routing_mode(routing_mode),
        "link": server.get("link", ""),
        "extra": server.get("extra", []),
    }, ensure_ascii=False))


def _saved_state() -> dict:
    """Сохранённое состояние; всё, что не объект, считаем пустым.

    Валидный JSON вида ``null``/``[]``/``"x"`` раньше возвращался как есть и
    ронял ``status()``/``saved_server()`` на ``.get`` — трей молча умирал.
    """
    try:
        data = json.loads(state_path().read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return {}
    return data if isinstance(data, dict) else {}


def saved_server() -> dict | None:
    """Сервер из сохранённого состояния — чтобы перезапустить на нём же."""
    saved = _saved_state()
    link = saved.get("link") or ""
    if not link:
        return None
    try:
        server = parse_link(link)
    except Exception:  # noqa: BLE001
        return None
    server["latency"] = saved.get("latency", -1)
    return server


def status() -> dict:
    running = is_running()
    saved = _saved_state() if running else {}
    server = RUNNING.get("server") or saved
    return {
        "running": running,
        "server": server.get("name") or server.get("server", ""),
        "host": server.get("host", ""),
        "latency": server.get("latency", -1),
        "port": RUNNING.get("port") or saved.get("port") or DEFAULT_PORT,
        "system_proxy": system_proxy_enabled(),
        "since": RUNNING.get("since") or saved.get("since", 0),
        # True = поток через прокси (youtube_via_vpn или резервный режим).
        # Конкретные группы — в ``youtube_proxy``/``discord_proxy`` ниже.
        "stream": bool(RUNNING.get("stream", saved.get("stream", False))),
        # Фактические маршруты групп: status() отдаёт их и для старой записи
        # состояния, где есть только общий ``stream``.
        "youtube_proxy": bool(RUNNING.get(
            "youtube_proxy", saved.get("youtube_proxy",
                                       RUNNING.get("stream", saved.get("stream", False))))),
        "discord_proxy": bool(RUNNING.get(
            "discord_proxy", saved.get("discord_proxy",
                                       RUNNING.get("stream", saved.get("stream", False))))),
        "blocked_list": _blocked_available(),
        # Режим маршрутизации: фактический у работающего ядра, иначе из конфига.
        "routing_mode": _routing_mode(saved),
        # Фактические исключения системного прокси (ProxyOverride из реестра).
        "bypass": system_proxy_bypass(),
    }


def _routing_mode(saved: dict | None = None, use_config: bool = True) -> str:
    """Режим работающего ядра; без запуска — сохранённый или из конфига.

    ``use_config=False`` — только дешёвые чтения: ``config.load_config()`` на
    пустом ``zapret_dir`` запускает автопоиск каталога (обход диска), а
    ``coverage`` опрашивается каждые 5 секунд из ``status.collect``.
    """
    if RUNNING.get("routing_mode"):
        return config.normalise_routing_mode(RUNNING.get("routing_mode"))
    saved = _saved_state() if saved is None else saved
    if saved.get("routing_mode"):
        return config.normalise_routing_mode(saved.get("routing_mode"))
    if not use_config:
        return "blocked"
    try:
        return config.normalise_routing_mode(
            config.load_config().get("routing_mode"))
    except Exception:  # noqa: BLE001
        return "blocked"


def coverage() -> dict:
    """Дешёвый срез покрытия: без чтения и автопоиска конфига.

    ``status()`` при пустой записи о режиме зовёт ``config.load_config()``, а
    тот на пустом ``zapret_dir`` обходит диск (замер: 26 076 каталогов, ~2 с).
    ``status.collect`` опрашивается каждые 5 секунд, поэтому здесь только
    реестр и файл состояния.
    """
    saved = _saved_state()
    return {
        "routing_mode": _routing_mode(saved, use_config=False),
        "system_proxy": system_proxy_enabled(),
        "bypass": system_proxy_bypass(),
    }


def _status_server(info: dict | None = None) -> dict:
    """Текущий сервер словарём — единый контракт результата ``start``.

    ``status()`` отдаёт имя строкой (так его ждёт UI панели), но успешный
    ``start`` обязан отдавать объект: потребитель читает
    ``result["server"].get("name")``. Собирается из живого состояния, при его
    отсутствии — из сохранённого.
    """
    info = status() if info is None else info
    live = RUNNING.get("server") or {}
    saved = _saved_state() if info.get("running") else {}
    latency = info.get("latency", live.get("latency", saved.get("latency", -1)))
    return {
        "name": str(info.get("server") or live.get("name") or saved.get("name") or ""),
        "host": str(info.get("host") or live.get("host") or saved.get("host") or ""),
        "latency": latency if isinstance(latency, int) else -1,
        "link": str(live.get("link") or saved.get("link") or ""),
        "extra": list(live.get("extra") or saved.get("extra") or []),
    }


def _blocked_available() -> bool:
    """Есть ли валидный файл встроенного списка рядом с ядром."""
    try:
        from . import blocked

        return blocked._valid(blocked.bin_path())
    except Exception:  # noqa: BLE001
        return False


def _terminate(process) -> None:
    """terminate → wait → kill: следующий start не должен гоняться с прежним.

    Ждём завершения на каждом шаге: ``terminate`` только просит закрыться, а
    живое ядро держит порт и перезаписанный конфиг. Исключения здесь
    разнородны (TimeoutExpired у Popen, NoSuchProcess у psutil, OSError у
    Windows), поэтому ловим «что угодно» — гашение всё равно best-effort.
    """
    try:
        process.terminate()
    except Exception:  # noqa: BLE001
        pass
    try:
        process.wait(timeout=6)
        return
    except Exception:  # noqa: BLE001
        pass
    try:
        process.kill()
        process.wait(timeout=3)
    except Exception:  # noqa: BLE001
        pass


def _kill_process() -> None:
    """Гасит наш Xray, не трогая системный прокси."""
    process = RUNNING.pop("process", None)
    if process is not None and process.poll() is None:
        _terminate(process)
    other = find_process()
    if other is not None:
        _terminate(other)
    _close_log()


def restart_with_stream(enable: bool, cfg: dict | None = None) -> dict:
    """Переключает режим YouTube/Discord, перезапуская Xray на том же сервере.

    ``enable=True`` — zapret не работает, поэтому YouTube и Discord уходят
    через сервер. ``False`` — снова напрямую под zapret.
    """
    with _LOCK:
        return _restart_with_stream(enable, cfg)


def _restart_with_stream(enable: bool, cfg: dict | None = None) -> dict:
    """Тело ``restart_with_stream`` — вызывается под замком."""
    cfg = cfg or config.load_config()
    if not is_running():
        return {"ok": False, "error": "прокси не подключён"}

    saved = _saved_state()
    current_stream = bool(saved.get("stream", False))
    current_youtube = bool(saved.get("youtube_proxy", current_stream))
    current_discord = bool(saved.get("discord_proxy", current_stream))
    # Резерв уводит в VPN обе группы. Выключение возвращает YouTube к его
    # флагу, а Discord — напрямую. Сравнение только общего ``stream``
    # пропускало переход «YouTube уже через VPN, Discord ещё нет».
    want_youtube = True if enable else bool(cfg.get("youtube_via_vpn"))
    want_discord = bool(enable)
    if (current_youtube, current_discord) == (want_youtube, want_discord):
        return {"ok": True, "unchanged": True, "stream": current_stream}

    port = int(saved.get("port") or cfg.get("xray_port") or DEFAULT_PORT)
    server = None
    link = saved.get("link") or ""
    if link:
        try:
            server = parse_link(link)
            server["latency"] = saved.get("latency", -1)
        except Exception:  # noqa: BLE001
            server = None
    if server is None:
        server = pick_server()
    if server is None:
        return {"ok": False, "error": "нет доступных серверов"}

    server["extra"] = saved.get("extra") or []
    _kill_process()
    time.sleep(0.6)
    result = start(cfg, extra_domains=server["extra"], server=server,
                   stream_via_proxy=enable)
    return result


def start(cfg: dict | None = None, extra_domains: list[str] | None = None,
          server: dict | None = None, stream_via_proxy: bool = False,
          direct_domains: list[str] | None = None,
          discord_via_proxy: bool | None = None) -> dict:
    """Поднимает Xray на выбранном сервере и включает системный прокси.

    ``direct_domains=None`` — взять оверрайды из ``routes``. Домены прокси из
    оверрайдов добавляются к ``extra_domains``. Замок не даёт UI и надзирателю
    поднять два ядра одновременно.
    """
    with _LOCK:
        return _start(cfg, extra_domains, server, stream_via_proxy,
                      direct_domains, discord_via_proxy)


def _effective_stream(cfg: dict, stream_via_proxy: bool = False) -> bool:
    """Резервный режим или принудительный YouTube через VPN из настроек."""
    return bool(stream_via_proxy or (cfg or {}).get("youtube_via_vpn"))


def _desired_stream(cfg: dict, saved_stream: bool = False) -> bool:
    """Какой режим потока нужен сейчас (без учёта явного запроса).

    Флаг ``youtube_via_vpn`` важнее всего; иначе — только резервный режим:
    YouTube/Discord через VPN, когда zapret не запущен. Сохранённый ``stream``
    используется лишь как запасной вариант, если статус собрать не удалось —
    иначе после выключения флага режим остался бы включённым.
    """
    if (cfg or {}).get("youtube_via_vpn"):
        return True
    if not (cfg or {}).get("xray_stream_fallback", True):
        return False
    try:
        from . import status as status_module

        zapret = (status_module.collect(cfg).get("zapret") or {})
        return not bool(zapret.get("running"))
    except Exception:  # noqa: BLE001
        return bool(saved_stream)


def _fallback_active(cfg: dict) -> bool:
    """Идёт ли резервный режим: zapret включён в настройках, но не запущен.

    В резервном режиме в прокси уходят обе группы — без zapret и YouTube,
    и Discord напрямую не открываются. Ошибку статуса считаем «не резервом»:
    лишний VPN для Discord хуже, чем прямой маршрут под работающий zapret.
    """
    if not (cfg or {}).get("xray_stream_fallback", True):
        return False
    try:
        from . import status as status_module

        zapret = (status_module.collect(cfg).get("zapret") or {})
        return not bool(zapret.get("running"))
    except Exception:  # noqa: BLE001
        return False


def _blocked_preset(cfg: dict) -> tuple[str | None, bool]:
    """Правило встроенного списка Re:filter и признак «файл на месте».

    Возвращает ``(rule, ok)``: ``rule`` — ``ext:<файл>:REFILTER`` или ``None``.
    Сеть не используется, только локальная копия рядом с ядром.
    """
    if not (cfg or {}).get("blocked_list_enabled", True):
        return None, False
    try:
        from . import blocked

        path = blocked.ensure()
        if path is not None:
            return f"ext:{path.name}:{blocked.CATEGORY}", True
    except Exception:  # noqa: BLE001
        pass
    return None, False


def _start(cfg: dict | None = None, extra_domains: list[str] | None = None,
           server: dict | None = None, stream_via_proxy: bool = False,
           direct_domains: list[str] | None = None,
           discord_via_proxy: bool | None = None) -> dict:
    """Тело ``start`` — вызывается под замком."""
    cfg = cfg or config.load_config()
    fallback = _fallback_active(cfg)
    stream = bool(_effective_stream(cfg, stream_via_proxy) or fallback)
    # Маршрут Discord из конфига: "vpn" безусловно ведёт домены в туннель,
    # "zapret" оставляет их прямому каналу (voice UDP обрабатывает zapret).
    discord_via = config.normalise_discord_via(cfg.get("discord_via"))
    if discord_via == "vpn":
        discord_via_proxy = True
    elif discord_via_proxy is None:
        try:
            discord_via_proxy = bool(
                config.load_state().get("zapret_user_off"))
        except Exception:  # noqa: BLE001
            discord_via_proxy = False
    # Фактические маршруты: YouTube — по потоку, Discord — по своему флагу или
    # по резервному режиму. Эти же значения уходят в состояние и системный прокси.
    youtube_proxy = bool(stream)
    discord_proxy = bool(discord_via_proxy or fallback)
    try:
        droute_port = int(cfg.get("droute_socks_port") or 10819)
    except (TypeError, ValueError):
        droute_port = 10819
    # Игровой режим WARNO: пара Droute лежит в каталоге игры, inbound droute
    # обязан идти в туннель независимо от zapret.
    game_via_proxy = bool(cfg.get("droute_game_enabled"))
    if is_running():
        info = status()
        try:
            actual_port = int(info.get("port") or DEFAULT_PORT)
        except (TypeError, ValueError):
            actual_port = DEFAULT_PORT
        # Фактический режим потока, а не из конфига: конфиг мог измениться
        # уже после запуска ядра.
        actual_stream = bool(info.get("stream", stream))
        actual_youtube = bool(info.get("youtube_proxy", actual_stream))
        actual_discord = bool(info.get("discord_proxy", actual_stream))
        if cfg.get("xray_system_proxy", True):
            # Ядро уже работает, но системный прокси мог остаться выключенным
            # после падения/перезапуска — браузеры не должны ходить мимо.
            try:
                set_system_proxy(True, actual_port, actual_youtube,
                                 actual_discord)
            except Exception:  # noqa: BLE001
                pass
        # Контракт один для обеих веток: ``server`` — словарь, порт и stream
        # фактические. Строка в ``server`` давала AttributeError в app.set_proxy
        # (``result["server"].get("name")``), и busy залипал навсегда.
        info["server"] = _status_server(info)
        info["port"] = actual_port
        info["stream"] = actual_stream
        return {"ok": True, "already": True, **info}

    exe = ensure_core()
    if exe is None:
        return {"ok": False, "error": "не найдено ядро Xray (xray.exe)"}

    if server is None:
        try:
            links = collect_links(cfg)
        except ValueError as exc:
            return {"ok": False, "error": str(exc)}
        except Exception as exc:  # noqa: BLE001
            return {"ok": False, "error": f"конфиги недоступны: {type(exc).__name__}"}
        server = pick_server(links)
    if server is None:
        return {"ok": False, "error": "нет доступных серверов"}

    port = int(cfg.get("xray_port") or DEFAULT_PORT)
    if _port_open(port):
        # Наш Xray не найден (иначе вернулись бы выше), значит порт держит
        # чужой процесс: ядро не стартует, а ложный ok оставил бы UI уверенным,
        # что VPN поднят. Конфиг при этом не трогаем.
        return {"ok": False, "error": f"порт {port} занят другим процессом"}
    extra, legacy_direct = _config_route_lists(cfg, extra_domains)
    # Оверрайды аудита маршрутов: что проверки требуют вести через прокси.
    from . import routes

    priority_proxy: list[str] = []
    try:
        priority_proxy = routes.proxy_domains()
        extra += priority_proxy
        if direct_domains is None:
            direct_domains = routes.direct_domains()
    except Exception:  # noqa: BLE001
        pass
    # Домены «всегда напрямую»: оверрайды аудита плюс legacy-настройка конфига.
    direct_all = list(direct_domains or []) + legacy_direct
    user_map = cfg.get("xray_routes")
    if not isinstance(user_map, dict):
        user_map = {}
    blocked_rule, blocked_ok = _blocked_preset(cfg)
    mode = config.normalise_routing_mode(cfg.get("routing_mode"))
    config_path = config.config_dir() / "xray-config.json"
    # Bootstrap адреса сервера до старта туннеля: DNS внутри конфига — DoH,
    # а его трафик уходит в proxy. Без заранее известного IP сервера ядро
    # резолвило бы адрес сервера через туннель к этому же серверу.
    dns_hosts: dict[str, list[str]] = {}
    server_host = str(server.get("host") or "")
    if server_host and not _is_ip_like(server_host):
        resolved = doh_resolve(server_host, timeout=2.5)
        if resolved:
            dns_hosts[server_host] = resolved[:2]
    built = build_config(server, port, extra, stream, direct_all, user_map,
                         blocked_rule, mode, servers=cached_servers(),
                         current_server=server, dns_hosts=dns_hosts,
                         priority_proxy_domains=priority_proxy,
                         droute_port=droute_port,
                         discord_via_proxy=bool(discord_via_proxy),
                         discord_via=discord_via,
                         stream_fallback=fallback,
                         game_via_proxy=game_via_proxy,
                         tun_enabled=bool(cfg.get("tun_enabled")),
                         xray_stats_port=_stats_port(
                             cfg.get("xray_stats_port") or 10085))
    for warning in built.warnings:
        _warn_once(warning, warning)
    payload = json.dumps(built, ensure_ascii=False, indent=2)
    config.atomic_write(config_path, payload)
    try:
        written = config_path.read_text(encoding="utf-8")
    except OSError:
        written = ""
    if written != payload:
        return {"ok": False, "error": "не записать конфиг Xray"}

    # Вывод ядра пишем в файл: PIPE никто не вычитывает, и при заполнении
    # буфера Xray встаёт намертво.
    _trim_log()
    try:
        log_handle = open(_log_path(), "ab")
    except OSError as exc:
        return {"ok": False, "error": f"не открыть журнал Xray: {exc}"}
    env = dict(os.environ, XRAY_LOCATION_ASSET=str(exe.parent))
    try:
        process = subprocess.Popen(
            [str(exe), "-c", str(config_path)],
            cwd=str(exe.parent), env=env,
            stdin=subprocess.DEVNULL, stdout=log_handle, stderr=subprocess.STDOUT,
            close_fds=True,
            creationflags=actions.CREATE_NO_WINDOW,
        )
    except OSError as exc:
        log_handle.close()
        return {"ok": False, "error": f"не запустить Xray: {exc}"}

    RUNNING.update({"process": process, "server": server, "port": port,
                    "since": time.time(), "config": str(config_path),
                    "stream": bool(stream), "routing_mode": mode,
                    "youtube_proxy": youtube_proxy,
                    "discord_proxy": discord_proxy,
                    "log": log_handle})
    _save_state(server, port, stream, mode,
                youtube_proxy=youtube_proxy, discord_proxy=discord_proxy)

    # Ждём, пока порт начнёт слушать.
    deadline = time.time() + 15
    while time.time() < deadline:
        time.sleep(0.3)
        if process.poll() is not None:
            _close_log()
            RUNNING.clear()
            # Прокси мог остаться включённым с прошлого запуска: без снятия
            # после неудачного рестарта браузер ходит в мёртвый 127.0.0.1:port
            # и остаётся без интернета до следующей синхронизации.
            if cfg.get("xray_system_proxy", True):
                set_system_proxy(False, port)
            return {"ok": False, "error": "Xray завершился при запуске",
                    "log": _read_log()}
        if _port_open(port):
            if cfg.get("xray_system_proxy", True):
                # Обход системного прокси — по фактическому маршруту групп:
                # Discord при своём выключенном флаге остаётся в обходе.
                set_system_proxy(True, port, youtube_proxy, discord_proxy)
            return {"ok": True, "server": server, "port": port,
                    "latency": server.get("latency", -1),
                    "blocked_list": blocked_ok}

    stop()
    return {"ok": False, "error": "порт прокси не открылся", "log": _read_log()}


def stop(restore_proxy: bool = True, port: int | None = None) -> dict:
    """Останавливает Xray и снимает системный прокси на фактическом порту."""
    with _LOCK:
        return _stop(restore_proxy, port)


def _stop(restore_proxy: bool = True, port: int | None = None) -> dict:
    """Тело ``stop`` — вызывается под замком."""
    actual_port = port
    if actual_port is None:
        actual_port = RUNNING.get("port")
    if actual_port is None:
        try:
            actual_port = _saved_state().get("port")
        except Exception:  # noqa: BLE001
            actual_port = None
    try:
        actual_port = int(actual_port or DEFAULT_PORT)
    except (TypeError, ValueError):
        actual_port = DEFAULT_PORT
    _kill_process()
    # Порт API статистики кэшируется на 5 с: без сброса после рестарта
    # ``xraystats.query()`` ещё читает исчезнувший порт (и старые счётчики).
    try:
        from . import xraystats

        xraystats.reset_cache()
    except Exception:  # noqa: BLE001 - статистика не критична для остановки
        pass
    if restore_proxy:
        set_system_proxy(False, actual_port)
    RUNNING.clear()
    return {"ok": True, "port": actual_port}


def restart(cfg: dict | None = None, server: dict | None = None,
            discord_via_proxy: bool | None = None) -> dict:
    with _LOCK:
        return _restart(cfg, server, discord_via_proxy)


def _restart(cfg: dict | None = None, server: dict | None = None,
             discord_via_proxy: bool | None = None) -> dict:
    """Тело ``restart`` — вызывается под замком."""
    stop()
    time.sleep(0.5)
    return start(cfg, server=server, discord_via_proxy=discord_via_proxy)


def _port_open(port: int) -> bool:
    try:
        with socket.create_connection(("127.0.0.1", port), timeout=1):
            return True
    except OSError:
        return False


def _stats_port(base: int) -> int:
    """Свободный порт API статистики: занятый занял бы чужой процесс и ядро
    не стартовало бы. Фактический порт всё равно читается из конфига."""
    try:
        port = int(base or 10085)
    except (TypeError, ValueError):
        port = 10085
    for _ in range(20):
        if not _port_open(port):
            return port
        port += 1
    return int(base or 10085)


def _log_path() -> Path:
    return config.config_dir() / "xray.log"


def _trim_log(limit: int = 256 * 1024) -> None:
    """Оставляет только хвост журнала: не храним историю посещений.

    Читается именно хвост: ``read_bytes()`` тянул в память весь файл, а он
    растёт с каждой ошибкой Xray.
    """
    path = _log_path()
    try:
        size = path.stat().st_size
        if size <= limit:
            return
        with open(path, "r+b") as handle:
            handle.seek(size - limit)
            data = handle.read()
            handle.seek(0)
            handle.write(data)
            handle.truncate()
    except OSError:
        pass


def _close_log() -> None:
    """Закрывает файл журнала ядра, если он открыт."""
    handle = RUNNING.pop("log", None)
    if handle is None:
        return
    try:
        handle.close()
    except OSError:
        pass


def _read_log(limit: int = 4096) -> str:
    """Хвост журнала Xray: ошибки старта отдаются вместе с ним."""
    try:
        with open(_log_path(), "rb") as handle:
            handle.seek(0, os.SEEK_END)
            size = handle.tell()
            handle.seek(max(0, size - limit))
            return handle.read().decode("utf-8", errors="replace")
    except OSError:
        return ""


# ---- список серверов, переключение, проверка ------------------------------


def servers_path() -> Path:
    return config.config_dir() / "xray-servers.json"


def scan_servers(timeout: float = 5.0) -> list[dict]:
    """Опрашивает свои конфиги и подписку, проверяет серверы и сохраняет список.

    Пустой набор источников даёт ``ValueError`` от ``collect_links`` —
    вызывающий показывает его текст как есть.
    """
    links = collect_links()
    alive = rank_servers(links, )
    rows = [{
        "name": s["name"], "host": s["host"], "port": s["port"],
        "latency": s["latency"], "link": s["link"],
    } for s in alive]
    config.atomic_write(
        servers_path(),
        json.dumps({"at": time.time(), "servers": rows}, ensure_ascii=False, indent=2),
    )
    return rows


def servers_at() -> float:
    """Время последнего успешного обновления списка серверов (0 — нет файла)."""
    try:
        data = json.loads(servers_path().read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return 0.0
    try:
        return float((data or {}).get("at") or 0.0)
    except (TypeError, ValueError):
        return 0.0


def refresh_servers(cfg: dict | None = None,
                    timeout: float = PROBE_TIMEOUT) -> dict:
    """Скачивает подписку и пересобирает ``xray-servers.json``.

    Проверка — только TCP (``probe_server``), без тяжёлого ``verify``: это
    обновление списка, а не выбор рабочего сервера. При сетевой ошибке или
    если не разобралась ни одна ссылка файл не трогается: старый список
    остаётся, ``ok`` False. Активный сервер (``xray-state.json``) не
    переписывается — выбор пользователя сохраняется.
    """
    cfg = cfg if cfg is not None else config.load_config()
    url = (cfg or {}).get("xray_subscription") or DEFAULT_SUBSCRIPTION
    links = list(user_links(cfg))
    if url:
        try:
            fetched = fetch_subscription(url)
            links += fetched
            _cache_subscription(fetched)
        except Exception as exc:  # noqa: BLE001
            _cache_subscription_error(type(exc).__name__)
            return {"ok": False, "count": 0,
                    "error": f"подписка не скачалась: {type(exc).__name__}"}
    unique: list[str] = []
    seen: set[str] = set()
    for link in links:
        text = str(link or "")
        if text and text not in seen:
            seen.add(text)
            unique.append(text)
    if not unique:
        return {"ok": False, "count": 0,
                "error": "нет подписки и своих конфигов"}

    parsed: list[dict] = []
    for link in unique:
        try:
            parsed.append(parse_link(link))
        except Exception:  # noqa: BLE001
            continue
    if not parsed:
        return {"ok": False, "count": 0, "error": "ссылки не разобраны"}

    deadline = time.monotonic() + SEARCH_BUDGET
    rows: list[dict] = []
    for server in parsed:
        remaining = deadline - time.monotonic()
        if remaining < 0.5:
            break
        latency = probe_server(
            server, timeout=min(float(timeout), max(0.5, remaining)))
        if latency < 0 or is_russian_server(server):
            continue
        rows.append({"name": server["name"], "host": server["host"],
                     "port": server["port"], "latency": latency,
                     "link": server["link"]})
    if not rows:
        return {"ok": False, "count": 0,
                "error": "ни один сервер не ответил"}
    rows.sort(key=lambda row: float(row.get("latency") or 9999))
    # Активный сервер, если он есть в новом списке, остаётся в нём как есть:
    # xray-state.json не переписываем, поэтому выбор не сбрасывается.
    config.atomic_write(
        servers_path(),
        json.dumps({"at": time.time(), "servers": rows},
                   ensure_ascii=False, indent=2),
    )
    return {"ok": True, "count": len(rows), "error": ""}


def cached_servers() -> list[dict]:
    """Сохранённый список серверов (без обращения к сети).

    Валидный JSON не того вида (``[]``, строка) раньше ронял ``.get``: файл
    правят руками, а список теперь нужен и сборке конфига.
    """
    try:
        data = json.loads(servers_path().read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return []
    rows = data.get("servers") if isinstance(data, dict) else None
    if not isinstance(rows, list):
        return []
    return [row for row in rows if isinstance(row, dict)]


def verify(target: str = VERIFY_HOST, timeout: float = 10.0) -> dict:
    """Проверяет туннель большой передачей через локальный прокси.

    Запрос идёт к ``speed.cloudflare.com/__down?bytes=262144`` (256 КБ) через
    сервер. Раньше читались 512 байт, и обрыв «после первых 16 КБ» проходил как
    успех; теперь успех — накопить не меньше ``VERIFY_MIN_BYTES``. Если статус
    >=500, соединение оборвалось или дедлайн вышел раньше — ``ok`` False и
    ``error="transfer interrupted"`` с числом реально полученных байт.

    ``target`` — host для проверки; по умолчанию ``VERIFY_HOST``. Сигнатура
    сохранена для прежних вызовов, передающих своё имя хоста.
    """
    import http.client
    import ssl

    started = time.perf_counter()
    result: dict = {"ok": False, "status": 0, "ms": 0, "bytes": 0}
    if not is_running():
        result["error"] = "не подключён"
        result["ms"] = round((time.perf_counter() - started) * 1000)
        return result
    port = int(status().get("port") or DEFAULT_PORT)
    host = str(target or VERIFY_HOST).strip() or VERIFY_HOST
    deadline = time.monotonic() + max(0.5, float(timeout))
    connection = None
    received = 0
    try:
        connection = http.client.HTTPSConnection(
            "127.0.0.1", port, timeout=max(0.5, deadline - time.monotonic()),
            context=ssl.create_default_context())
        connection.set_tunnel(host, 443)
        connection.request("GET", VERIFY_PATH,
                           headers={"User-Agent": "Mozilla/5.0",
                                    "Accept": "*/*"})
        response = connection.getresponse()
        http_status = int(getattr(response, "status", 0) or 0)
        result["status"] = http_status
        if http_status >= 500:
            result["error"] = f"HTTP {http_status}"
            return result
        while received < VERIFY_MIN_BYTES:
            if time.monotonic() >= deadline:
                result["error"] = "transfer interrupted"
                return result
            chunk = response.read(VERIFY_CHUNK)
            if not chunk:
                break
            received += len(chunk)
        result["bytes"] = received
        if received < VERIFY_MIN_BYTES:
            result["error"] = "transfer interrupted"
            return result
        result["ok"] = True
        return result
    except Exception as exc:  # noqa: BLE001
        result["bytes"] = received
        # Обрыв после первых байт — та самая «мёртвая после 16 КБ» ссылка.
        result["error"] = ("transfer interrupted" if received
                           else type(exc).__name__)
        return result
    finally:
        if connection is not None:
            try:
                connection.close()
            except Exception:  # noqa: BLE001
                pass
        result["ms"] = round((time.perf_counter() - started) * 1000)


def _apply_verified(server: dict, cfg: dict | None = None,
                    target: str = TUNNEL_VERIFY_TARGET,
                    timeout: float = TUNNEL_VERIFY_TIMEOUT) -> dict:
    """Применяет сервер и подтверждает живость запросом через туннель.

    ``switch_to`` сообщает ``ok`` уже по открытому порту; у мёртвого сервера
    порт тоже открыт. Поэтому здесь дополнительно идёт ``verify``. Без
    ``port`` в ответе (заглушка в тестах, чужой контракт) проверять нечего —
    доверяем флагу ``switch_to``. Как и в health, первый провал ещё не
    приговор: живой медленный сервер может один раз не ответить, поэтому
    повторяем запрос, и только два провала означают «мёртв».
    """
    result = switch_to(server, cfg)
    if not result.get("ok") or not result.get("port"):
        return result
    probe = verify(target=target, timeout=timeout)
    if not probe.get("ok"):
        time.sleep(0.5)
        probe = verify(target=target, timeout=timeout)
    result = dict(result)
    result["verify"] = probe
    result["ok"] = bool(probe.get("ok"))
    if not result["ok"]:
        result["error"] = ("сервер открыт, но запрос через туннель не прошёл: "
                           + str(probe.get("error")
                                 or f"HTTP {probe.get('status') or '?'}"))
    return result


def probe_tunnel(server: dict, cfg: dict | None = None,
                 target: str = TUNNEL_VERIFY_TARGET,
                 timeout: float = TUNNEL_VERIFY_TIMEOUT) -> bool:
    """Живой ли сервер: применяет его и проверяет запрос через туннель."""
    return bool(_apply_verified(server, cfg, target, timeout).get("ok"))


def wait_ready(timeout: float = 6.0, interval: float = 0.1) -> bool:
    """Ждёт готовности ядра: процесс жив и локальный порт принимает соединения.

    ``switch_to`` возвращает ``ok`` раньше, чем порт реально начал слушать;
    ``verify`` в это окно получал ложные TimeoutError. Ожидание короткое:
    это не проверка сервера, а синхронизация с только что запущенным ядром.
    """
    deadline = time.monotonic() + max(0.1, float(timeout))
    while time.monotonic() < deadline:
        try:
            if is_running():
                port = int(status().get("port") or DEFAULT_PORT)
                if _port_open(port):
                    return True
        except Exception:  # noqa: BLE001
            pass
        time.sleep(max(0.01, float(interval)))
    return False


def pick_verified_server(cfg: dict | None = None,
                         timeout: float = 8.0, limit: int = 5,
                         budget: float = 45.0) -> tuple[dict | None, dict]:
    """Выбирает сервер, который проходит глубокую проверку передачи.

    Сначала проверяется текущий активный сервер. Если он мёртв — перебираются
    кандидаты из ``cached_servers`` (без РФ и текущего): ``switch_to`` →
    ``wait_ready`` → ``verify``. Первый прошедший возвращается; если не прошёл
    никто, исходный сервер возвращается на место, чтобы не оставить чужой
    мёртвый. Исключения наружу не летят: причина — в ``info["error"]``.
    """
    info: dict = {"error": "", "checked": 0, "switched": "", "restored": False}
    cfg = cfg if cfg is not None else config.load_config()
    deadline = time.monotonic() + max(5.0, float(budget))
    current: dict | None = None
    try:
        current = saved_server()
        if current is not None and not is_russian_server(current):
            info["current"] = str(current.get("name") or current.get("host") or "")
            if wait_ready(timeout=max(1.0, float(timeout))) and verify(
                    timeout=float(timeout)).get("ok"):
                return current, info
        info["checked"] += 1
        tried = 0
        for row in cached_servers():
            if tried >= max(1, int(limit)) or time.monotonic() >= deadline:
                break
            if is_russian_server(row):
                continue
            if current is not None and _server_row_ids(row) & _server_row_ids(current):
                continue
            try:
                candidate = parse_link(str(row.get("link") or ""))
            except Exception:  # noqa: BLE001
                continue
            candidate["latency"] = row.get("latency", -1)
            tried += 1
            result = switch_to(candidate, cfg)
            if not result.get("ok"):
                continue
            if not wait_ready(timeout=max(1.0, float(timeout))):
                continue
            probe = verify(timeout=float(timeout))
            info["checked"] += 1
            if probe.get("ok"):
                info["switched"] = str(candidate.get("name")
                                       or candidate.get("host") or "")
                return candidate, info
        info["error"] = "нет сервера, проходящего проверку передачи"
    except Exception as exc:  # noqa: BLE001
        info["error"] = f"{type(exc).__name__}: {exc}"
    finally:
        if info.get("error") and current is not None:
            # Возвращаем исходный сервер: чужой мёртвый оставлять нельзя.
            try:
                restored = switch_to(current, cfg)
                info["restored"] = bool(restored.get("ok")
                                        and wait_ready(timeout=max(1.0, float(timeout))))
            except Exception as exc:  # noqa: BLE001
                info["restore_error"] = type(exc).__name__
    return None, info


def config_is_full_tunnel() -> bool:
    """Собран ли текущий xray-config.json в режиме полного туннеля.

    Первый outbound — маршрут по умолчанию: ``proxy`` в TUN, ``direct`` в
    обычном режиме. Нужно, чтобы после выключения TUN не оставить конфиг
    TUN-стиля (весь трафик через VPN при ``tun_enabled=False``).
    """
    try:
        data = json.loads(config_path().read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return False
    outbounds = data.get("outbounds") if isinstance(data, dict) else None
    if not isinstance(outbounds, list) or not outbounds:
        return False
    first = outbounds[0] if isinstance(outbounds[0], dict) else {}
    return str(first.get("tag") or "") == "proxy"


def switch_to(server: dict, cfg: dict | None = None) -> dict:
    """Перезапускает Xray на указанном сервере, сохраняя режим и настройки."""
    with _LOCK:
        return _switch_to(server, cfg)


def _switch_to(server: dict, cfg: dict | None = None) -> dict:
    """Тело ``switch_to`` — вызывается под замком.

    Режим берётся только из текущего флага: копия cfg с явным
    ``tun_enabled=bool(...)`` не даёт старой сборке утащить TUN-маршрут в
    обычный режим.
    """
    cfg = dict(cfg) if isinstance(cfg, dict) else config.load_config()
    cfg["tun_enabled"] = bool(cfg.get("tun_enabled"))
    saved = _saved_state()
    server = dict(server)
    server["extra"] = saved.get("extra") or []
    stream = _desired_stream(cfg, bool(saved.get("stream", False)))
    if is_running():
        _kill_process()
        time.sleep(0.6)
    return start(cfg, extra_domains=server["extra"], server=server,
                 stream_via_proxy=stream)


def switch_server(exclude: set[str] | None = None, cfg: dict | None = None,
                  limit: int = SWITCH_VERIFY_LIMIT, rescan: bool = True,
                  timeout: float = TUNNEL_VERIFY_TIMEOUT) -> dict:
    """Подбирает другой сервер (кроме тех, что уже подвели) и переключается.

    Замок на весь перебор не держим: ``switch_to`` берёт его коротко на
    применение одного кандидата, а ``scan_servers`` и проверки идут без него.
    ``limit`` — бюджет кандидатов суммарно, ``rescan=False`` отключает
    повторное чтение подписки, ``timeout`` — предел одного запроса.
    """
    return _switch_server(exclude, cfg, limit, rescan, timeout)


def _server_row_ids(row: dict) -> set[str]:
    """Опознание сервера из списка: и ``host``, и ``name`` (guard пишет оба)."""
    row = row or {}
    return {str(row.get(key) or "").strip()
            for key in ("host", "name")} - {""}


def _switch_candidates(rows: list[dict], exclude: set[str], cfg: dict | None,
                       limit: int,
                       timeout: float = TUNNEL_VERIFY_TIMEOUT
                       ) -> tuple[dict, set[str], int]:
    """Проверяет кандидатов по порядку, пока один не пройдёт туннель.

    Возвращает результат первого живого сервера, опознание всех, кого успели
    применить, и сколько кандидатов реально проверено: это общий бюджет.
    """
    candidates = [r for r in rows
                  if not (_server_row_ids(r) & exclude)
                  and not is_russian_server(r)]
    if not candidates:
        # Все подходящие подвели: повторяем зарубежные, но РФ не берём —
        # через российский шлюз заблокированное всё равно не откроется.
        candidates = [r for r in rows if not is_russian_server(r)]
    if not candidates:
        return ({"ok": False, "error": "нет доступных зарубежных серверов"},
                set(), 0)
    candidates.sort(key=lambda r: float(r.get("latency") or 9999))
    attempted: set[str] = set()
    used = 0
    last: dict = {"ok": False, "error": "нет доступных серверов"}
    for chosen in candidates[:max(1, int(limit))]:
        used += 1
        attempted |= _server_row_ids(chosen)
        try:
            server = parse_link(chosen["link"])
        except Exception as exc:  # noqa: BLE001
            last = {"ok": False, "error": f"сервер не разобран: {type(exc).__name__}"}
            continue
        server["latency"] = chosen.get("latency", -1)
        result = _apply_verified(server, cfg, timeout=timeout)
        if result.get("ok"):
            return result, attempted, used
        last = result
    return last, attempted, used


def _no_verified_server(result: dict, used: int) -> dict:
    """Итог перебора: все кандидаты применены, но передачу не прошёл ни один."""
    if result.get("ok") or not used:
        return result
    result = dict(result)
    result["ok"] = False
    result["error"] = "нет сервера, проходящего проверку передачи"
    return result


def _switch_server(exclude: set[str] | None = None, cfg: dict | None = None,
                   limit: int = SWITCH_VERIFY_LIMIT, rescan: bool = True,
                   timeout: float = TUNNEL_VERIFY_TIMEOUT) -> dict:
    """Тело ``switch_server``: ``limit`` кандидатов суммарно на оба прохода.

    Сервер считается подходящим только после запроса через туннель: открытый
    TCP-порт у мёртвого сервера ничего не доказывает, а РКН рвёт передачу
    после первых ~16 КБ. Перебор идёт по задержке и продолжается на следующем
    кандидате, если глубокая проверка провалилась; если не прошёл никто —
    честная ошибка «нет сервера, проходящего проверку передачи». Если бюджет
    не исчерпан и список кэша не подошёл — один раз перечитываем подписку
    (``scan_servers``), вдруг он устарел.
    """
    exclude = set(exclude or ())
    limit = max(1, int(limit))
    rows = cached_servers()
    scanned = False
    if not rows:
        try:
            rows = scan_servers()
        except Exception as exc:  # noqa: BLE001
            return {"ok": False, "error": f"серверы недоступны: {type(exc).__name__}"}
        scanned = True
    result, attempted, used = _switch_candidates(
        rows, exclude, cfg, limit, timeout)
    if result.get("ok") or scanned or not rescan or used >= limit:
        return _no_verified_server(result, used)
    try:
        fresh = scan_servers()
    except Exception as exc:  # noqa: BLE001
        # Сеть/подписка подвели — отдаём настоящую причину последнего сервера.
        result = dict(result)
        result.setdefault("error", f"список серверов не обновился: {type(exc).__name__}")
        return result
    # Уже проверенных в этом вызове не гоняем повторно.
    fresh = [r for r in fresh if not (_server_row_ids(r) & (exclude | attempted))]
    if not fresh:
        return _no_verified_server(result, used)
    retried, _, used_retry = _switch_candidates(
        fresh, exclude | attempted, cfg, limit - used, timeout)
    return _no_verified_server(retried, used + used_retry)


# ---- системный прокси -----------------------------------------------------

_INTERNET_SETTINGS = r"Software\Microsoft\Windows\CurrentVersion\Internet Settings"


def system_proxy_enabled() -> bool:
    try:
        import winreg

        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, _INTERNET_SETTINGS) as key:
            return int(winreg.QueryValueEx(key, "ProxyEnable")[0]) == 1
    except OSError:
        return False


def system_proxy_server() -> str:
    """Текущий ProxyServer из HKCU (пусто - нет/не ставили)."""
    try:
        import winreg

        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, _INTERNET_SETTINGS) as key:
            return str(winreg.QueryValueEx(key, "ProxyServer")[0] or "")
    except OSError:
        return ""


def system_proxy_bypass() -> list[str]:
    """Фактический ProxyOverride: что системный прокси обходит стороной.

    Читается из реестра, а не пересчитывается: панель показывает реальное
    состояние, даже если список исключений писал другой экземпляр.
    """
    try:
        import winreg

        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, _INTERNET_SETTINGS) as key:
            raw = str(winreg.QueryValueEx(key, "ProxyOverride")[0] or "")
    except OSError:
        return []
    return [part.strip() for part in raw.split(";") if part.strip()]


def _is_ip_like(name: str) -> bool:
    """Адрес или его маска (``127.*``, ``::1``), а не домен."""
    if ":" in name or "/" in name:
        return True
    return bool(re.fullmatch(r"[\d.*]+", name))


def count_bypass_domains(entries: list[str]) -> int:
    """Сколько настоящих доменов исключено из системного прокси.

    Реестр хранит служебные записи (``<local>``, локальные адреса) и каждое
    имя дважды — ``x.com`` и ``*.x.com``. Без свёртки «Исключено: N» выходило
    вдвое больше доменов, чем есть на самом деле.
    """
    names: set[str] = set()
    for raw in entries or []:
        text = str(raw or "").strip().lower()
        if text.startswith("*."):
            text = text[2:]
        text = text.strip(".")
        if not text or text.startswith(("*", "<")) or text == "localhost":
            continue
        if _is_ip_like(text):
            continue
        names.add(text)
    return len(names)



def _group_is_proxied(group: tuple[str, ...], proxy_set: set[str]) -> bool:
    """Есть ли в пользовательских proxy-правилах домен этой группы."""
    for name in proxy_set:
        for member in group:
            if name == member or name.endswith("." + member):
                return True
    return False


def _proxy_bypass_list(stream_via_proxy: bool | None = None,
                       discord_via_proxy: bool | None = None,
                       cfg: dict | None = None) -> str:
    """Исключения системного прокси.

    Базовые сети, пользовательские и аудиторские direct-домены. Домены группы,
    которая идёт напрямую под zapret, тоже добавляются в обход системного
    прокси — иначе браузер гонит TCP через локальный Xray лишним хопом.
    Группы считаются раздельно: ``stream_via_proxy`` — YouTube,
    ``discord_via_proxy`` — Discord (``None`` — как у YouTube, для старых
    вызовов). Если домен явно отправлен в VPN пользовательским правилом,
    он в обход не попадает.
    """
    from . import routes

    parts = ["localhost", "127.*", "10.*", "172.16.*", "192.168.*", "<local>"]
    if cfg is None:
        # Без готового cfg path-поиск zapret (autodetect) обходит диски;
        # в цикле трея это недопустимо, поэтому вызывающий передаёт cfg.
        try:
            cfg = config.load_config()
        except Exception:  # noqa: BLE001
            cfg = {}
    user_direct, user_proxy = routes.user_routes(cfg)
    proxy_set = set(user_proxy)
    try:
        # audit-эскалация (source=escalation) уже ведёт домен через Xray:
        # такой домен нельзя исключать из системного прокси, иначе браузер
        # пойдёт direct и минует рабочий маршрут через VPN.
        proxy_set |= {str(d).strip().lower() for d in routes.proxy_domains() if d}
    except Exception:  # noqa: BLE001
        pass
    try:
        audit_direct = routes.direct_domains()
    except Exception:  # noqa: BLE001
        audit_direct = []
    if config.normalise_routing_mode((cfg or {}).get("routing_mode")) == "all":
        # В режиме "all" audit-direct в исключениях системного прокси означал
        # бы прямой ход мимо VPN — та же утечка, что и в правилах Xray.
        audit_direct = []
    # Если есть xray_routes, старые списки не учитываем вовсе.
    legacy = ([] if isinstance(cfg.get("xray_routes"), dict)
              else [str(item or "") for item in (cfg.get("xray_direct_domains") or [])])

    entries: list[tuple[str, bool]] = []
    for name in user_direct + audit_direct:
        if name and name not in proxy_set:
            entries.append((name, True))
    for raw in legacy:
        name = routes.clean_domain(raw)
        if name and name not in proxy_set:
            entries.append((name, raw.strip().startswith("*.")))
    if config.normalise_routing_mode((cfg or {}).get("routing_mode")) != "all":
        # В режиме "all" YouTube/Discord идут через VPN, поэтому в обход
        # системного прокси их не добавляем: иначе браузер ходил бы мимо.
        # Домены группы, которая реально идёт напрямую под zapret, остаются
        # в обходе: у YouTube и Discord теперь разные флаги.
        youtube_proxied = (bool(stream_via_proxy)
                           or _group_is_proxied(YOUTUBE_GROUP, proxy_set))
        discord_proxied = (
            bool(stream_via_proxy) if discord_via_proxy is None
            else bool(discord_via_proxy)
        ) or _group_is_proxied(DISCORD_GROUP, proxy_set)
        for raw in STREAM_DOMAINS:
            name = routes.clean_domain(raw)
            if not name or name.startswith("geosite:"):
                continue
            if name in YOUTUBE_GROUP and youtube_proxied:
                continue
            if name in DISCORD_GROUP and discord_proxied:
                continue
            if any(p == name or p.endswith("." + name) for p in proxy_set):
                continue
            entries.append((name, True))
    for name, wildcard in entries:
        if name not in parts:
            parts.append(name)
        alias = f"*.{name}"
        if wildcard and alias not in parts:
            parts.append(alias)
    return ";".join(parts)


def _bypass_items(value) -> list[str]:
    """Элементы ProxyOverride: строка из реестра или готовый список."""
    if isinstance(value, str):
        parts = value.split(";")
    else:
        parts = list(value or [])
    return [str(part).strip() for part in parts if str(part or "").strip()]


def _is_stream_entry(name: str) -> bool:
    """Относится ли запись обхода к группам YouTube/Discord."""
    text = str(name or "").strip().lower()
    if text.startswith("*."):
        text = text[2:]
    for group in (YOUTUBE_GROUP, DISCORD_GROUP):
        for member in group:
            if text == member or text.endswith("." + member):
                return True
    return False


def _merge_bypass(desired: list[str], actual: list[str]) -> list[str]:
    """Желаемый обход плюс чужие записи, не относящиеся к нашим группам.

    Записи YouTube/Discord — наши: если группа ушла в VPN, её домены должны
    исчезнуть из исключений. Остальные записи (старые Steam, корпоративные,
    добавленные вручную) сохраняем: мы не знаем, кто их поставил.
    """
    wanted = {item.lower() for item in desired}
    merged = list(desired)
    for item in actual:
        key = item.lower()
        if key in wanted or _is_stream_entry(item):
            continue
        merged.append(item)
        wanted.add(key)
    return merged


def refresh_system_proxy_bypass(youtube_proxy: bool = False,
                                discord_proxy: bool | None = None,
                                cfg: dict | None = None) -> dict:
    """Обновляет ProxyOverride, только если он разошёлся с желаемым списком.

    Нужен, когда системный прокси уже включён и указывает на нас: иначе
    после смены маршрута (например, включения ``youtube_via_vpn``) в реестре
    остаётся старый обход до перезапуска ядра. Сравнение идёт по
    нормализованным записям, поэтому при совпадении реестр не трогаем.
    """
    if not sys.platform.startswith("win"):
        return {"ok": False, "error": "только Windows"}
    desired = _bypass_items(_proxy_bypass_list(youtube_proxy, discord_proxy,
                                               cfg))
    actual = _bypass_items(system_proxy_bypass())
    merged = _merge_bypass(desired, actual)
    if {item.lower() for item in merged} == {item.lower() for item in actual}:
        return {"ok": True, "changed": False}
    try:
        import winreg

        with winreg.CreateKeyEx(winreg.HKEY_CURRENT_USER, _INTERNET_SETTINGS, 0,
                                winreg.KEY_SET_VALUE) as key:
            winreg.SetValueEx(key, "ProxyOverride", 0, winreg.REG_SZ,
                              ";".join(merged))
    except OSError as exc:
        return {"ok": False, "error": str(exc)}
    _refresh_wininet()
    return {"ok": True, "changed": True, "count": len(merged)}


def proxy_backup_path() -> Path:
    """Где лежат настройки прокси, снятые перед первым включением."""
    return config.config_dir() / "proxy_backup.json"


def _load_proxy_backup() -> dict | None:
    """Прежние настройки прокси; ``None`` — бэкапа нет или он битый."""
    try:
        data = json.loads(proxy_backup_path().read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None
    return data if isinstance(data, dict) else None


def _store_proxy_backup(values: dict) -> None:
    config.atomic_write(proxy_backup_path(),
                        json.dumps(values, ensure_ascii=False, indent=2))


def _drop_proxy_backup() -> None:
    try:
        proxy_backup_path().unlink(missing_ok=True)
    except OSError:
        pass


def _read_proxy_values(key) -> dict:
    """Текущие ProxyEnable/ProxyServer/ProxyOverride; ``None`` — значения не было."""
    import winreg

    values: dict = {}
    for name in ("ProxyEnable", "ProxyServer", "ProxyOverride"):
        try:
            values[name] = winreg.QueryValueEx(key, name)[0]
        except OSError:
            values[name] = None
    return values


def _write_proxy_values(key, values: dict) -> None:
    """Возвращает прежние настройки; отсутствовавшие значения удаляются."""
    import winreg

    kinds = {"ProxyEnable": winreg.REG_DWORD, "ProxyServer": winreg.REG_SZ,
             "ProxyOverride": winreg.REG_SZ}
    for name, value in values.items():
        if name not in kinds:
            continue
        if value is None:
            try:
                winreg.DeleteValue(key, name)
            except OSError:
                pass
        else:
            winreg.SetValueEx(key, name, 0, kinds[name], value)


def set_system_proxy(enable: bool, port: int = DEFAULT_PORT,
                     stream_via_proxy: bool = False,
                     discord_via_proxy: bool | None = None) -> dict:
    """Включает/выключает системный прокси (только HKCU — права не нужны).

    ``stream_via_proxy`` и ``discord_via_proxy`` — фактические маршруты групп:
    по ним строится список обхода. Перед первой модификацией прежние значения
    (например, корпоративный прокси) кладутся в ``proxy_backup.json`` рядом с
    конфигом: раньше включение затирало ProxyServer/ProxyOverride, а выключение
    просто удаляло их, и настройки пользователя терялись навсегда.
    """
    if config.is_isolated():
        # Реестр прокси общий на машину: изолированный профиль его не трогает.
        return {"ok": False, "isolated": True,
                "error": "изолированный профиль: системный прокси не меняется"}
    if not sys.platform.startswith("win"):
        return {"ok": False}
    try:
        import winreg

        with winreg.CreateKeyEx(winreg.HKEY_CURRENT_USER, _INTERNET_SETTINGS, 0,
                                winreg.KEY_SET_VALUE | winreg.KEY_QUERY_VALUE) as key:
            if enable:
                own = f"127.0.0.1:{port}"
                try:
                    current, _kind = winreg.QueryValueEx(key, "ProxyServer")
                except OSError:
                    current = ""
                # Бэкап пишем один раз и только для чужих настроек: там
                # исходные значения пользователя. Существующий не
                # перезаписываем — иначе повторный «включить» запомнил бы уже
                # наш прокси и восстанавливать стало бы нечего.
                if (str(current or "").strip() != own
                        and _load_proxy_backup() is None):
                    _store_proxy_backup(_read_proxy_values(key))
                winreg.SetValueEx(key, "ProxyEnable", 0, winreg.REG_DWORD, 1)
                winreg.SetValueEx(key, "ProxyServer", 0, winreg.REG_SZ, own)
                winreg.SetValueEx(
                    key, "ProxyOverride", 0, winreg.REG_SZ,
                    _proxy_bypass_list(stream_via_proxy, discord_via_proxy),
                )
            else:
                own = f"127.0.0.1:{int(port)}"
                try:
                    current, _kind = winreg.QueryValueEx(key, "ProxyServer")
                except OSError:
                    current = ""
                if str(current or "").strip() != own:
                    # Не наш прокси (или его вообще нет) — не трогаем.
                    return {"ok": True, "enabled": True, "kept": True,
                            "server": str(current or "")}
                backup = _load_proxy_backup()
                saved_server = str((backup or {}).get("ProxyServer") or "").strip()
                if backup is not None and saved_server != own:
                    # Пользовательских настроек с тех пор не касались (иначе
                    # ProxyServer был бы другим) — возвращаем их.
                    _write_proxy_values(key, backup)
                    _drop_proxy_backup()
                    _refresh_wininet()
                    return {"ok": True, "enabled": bool(backup.get("ProxyEnable")),
                            "restored": True,
                            "server": str(backup.get("ProxyServer") or "")}
                # Бэкапа нет (или в нём наш же прокси) — просто выключаем.
                _drop_proxy_backup()
                winreg.SetValueEx(key, "ProxyEnable", 0, winreg.REG_DWORD, 0)
                try:
                    winreg.DeleteValue(key, "ProxyServer")
                except OSError:
                    pass
        _refresh_wininet()
        return {"ok": True, "enabled": enable, "port": port}
    except OSError as exc:
        return {"ok": False, "error": str(exc)}


def _refresh_wininet() -> None:
    """Сообщает Windows, что настройки прокси изменились."""
    try:
        wininet = ctypes.windll.wininet
        wininet.InternetSetOptionW(0, 39, 0, 0)  # SETTINGS_CHANGED
        wininet.InternetSetOptionW(0, 37, 0, 0)  # REFRESH
    except Exception:  # noqa: BLE001
        pass

"""Импорт ссылок VPN: вставленный текст → ссылки и серверы.

Чистая логика без сети. Разбор ссылок и JSON-конфигов не дублируется:
всё идёт через ``xray.links_from_text``/``xray.parse_link``. Здесь только
то, чего у ``xray`` нет: классификация вставки (подписка, ссылки, JSON),
построчные предупреждения и пределы входа.
"""

from __future__ import annotations

import json
import re
import urllib.parse

from . import xray

#: Больше не принимаем: подписка с сотнями серверов — это десятки КБ, а не
#: полмегабайта. Остаток отбрасывается с предупреждением.
MAX_INPUT_BYTES = 512 * 1024
#: Предел числа ссылок за один импорт (и за одно сохранение).
MAX_LINKS = 500

_BASE64_RE = re.compile(r"[A-Za-z0-9+/=_-]+")


def _normalise_text(text) -> str:
    """BOM и все варианты переводов строк → обычный текст с ``\\n``."""
    if not isinstance(text, str):
        return ""
    text = text.replace("\ufeff", "")
    return text.replace("\r\n", "\n").replace("\r", "\n")


def _truncate_bytes(text: str) -> tuple[str, bool]:
    """Обрезать вход до ``MAX_INPUT_BYTES`` по UTF-8, не разрезая символ."""
    raw = text.encode("utf-8")
    if len(raw) <= MAX_INPUT_BYTES:
        return text, False
    return raw[:MAX_INPUT_BYTES].decode("utf-8", "ignore"), True


def _subscription_url(text: str) -> str:
    """URL подписки, если вся вставка — одна http(s)-строка, иначе пусто.

    Содержимое по URL не угадываем: любая одиночная http(s)-ссылка считается
    подпиской, список серверов появится только при загрузке.
    """
    line = text.strip()
    if not line or any(ch.isspace() for ch in line):
        return ""
    if not line.lower().startswith(("http://", "https://")):
        return ""
    try:
        parts = urllib.parse.urlsplit(line)
        host = parts.hostname
    except ValueError:
        return ""
    return line if host else ""


def _looks_base64(text: str) -> bool:
    """Похожа ли вся вставка на base64-тело подписки (без ``://``)."""
    compact = "".join(text.split())
    return (len(compact) >= 8 and "://" not in compact
            and bool(_BASE64_RE.fullmatch(compact)))


def _protocol(link: str) -> str:
    return link.split("://", 1)[0].strip().lower()


def _servers_from_links(links: list[str],
                        lines: list[int] | None = None
                        ) -> tuple[list[dict], list[str]]:
    """Серверы через ``xray.parse_link`` и предупреждения о битых ссылках.

    Битая ссылка — предупреждение, а не исключение: остальные серверы
    импорта должны попасть в список. В тексте ошибки ``xray`` секретов нет.
    """
    servers: list[dict] = []
    warnings: list[str] = []
    for position, link in enumerate(links):
        try:
            parsed = xray.parse_link(link)
        except (ValueError, KeyError, TypeError) as exc:
            number = lines[position] if lines else 0
            where = f"строка {number}" if number else f"ссылка {position + 1}"
            warnings.append(f"{where}: {exc}")
            continue
        servers.append({
            "link": link,
            "protocol": _protocol(link),
            "host": str(parsed.get("host") or ""),
            "port": parsed.get("port"),
            "name": str(parsed.get("name") or ""),
        })
    return servers, warnings


def _limit_warning(total: int) -> str:
    return f"слишком много ссылок: оставлено {MAX_LINKS} из {total}"


def _scan_lines(text: str) -> tuple[list[str], list[int], list[str]]:
    """Построчный разбор: ссылки, их номера строк и предупреждения.

    Строка без поддерживаемой ссылки — предупреждение: молча терять вставку
    пользователя нельзя, он должен видеть, что именно не распозналось.
    """
    links: list[str] = []
    lines: list[int] = []
    warnings: list[str] = []
    seen: set[str] = set()
    for number, raw in enumerate(text.split("\n"), start=1):
        line = raw.strip()
        if not line:
            continue
        found = xray.links_from_text(line)
        if found:
            for link in found:
                if link not in seen:
                    seen.add(link)
                    links.append(link)
                    lines.append(number)
            continue
        if "://" in line:
            scheme = _protocol(line)
            warnings.append(
                f"строка {number}: протокол {scheme} не поддерживается")
        else:
            warnings.append(f"строка {number} не похожа на ссылку")
    return links, lines, warnings


#: Отказ без единого разобранного сервера: пустой список не должен затирать
#: прежние серверы в конфиге. Очистка — отдельным действием ``vpn_clear``.
NO_SERVERS_ERROR = "ни одного сервера не распознано — прежние сохранены"


def _payload(kind: str, links: list[str], servers: list[dict],
             warnings: list[str], error: str = "",
             subscription: str = "") -> dict:
    # Успех — только подписка (её серверы появятся при загрузке) или хотя бы
    # один разобранный сервер. Ссылка, которую ``xray`` не разобрал, успехом
    # не считается: UI иначе сохранила бы пустой список.
    ok = bool(subscription) or bool(servers)
    if not ok and not error and kind != "empty":
        error = NO_SERVERS_ERROR
    return {
        "ok": ok,
        "kind": kind,
        "subscription": subscription,
        "links": links,
        "servers": servers,
        "warnings": warnings,
        "error": error,
    }


def parse_input(text) -> dict:
    """Классифицировать вставку и собрать ссылки/серверы без сети.

    ``kind``: ``subscription`` — одиночная http(s)-ссылка; ``json`` — объект
    или массив JSON с серверами; ``links`` — всё остальное, что дало ссылки;
    ``empty`` — пустой ввод (не ошибка). ``error`` заполняется только когда
    не распознано ничего и ввод не пуст.
    """
    warnings: list[str] = []
    normalised, cut = _truncate_bytes(_normalise_text(text))
    if cut:
        warnings.append(
            f"вставка больше {MAX_INPUT_BYTES // 1024} КБ — остаток отброшен")
    if not normalised.strip():
        return _payload("empty", [], [], warnings)

    subscription = _subscription_url(normalised)
    if subscription:
        return _payload("subscription", [], [], warnings,
                        subscription=subscription)

    stripped = normalised.strip()
    # JSON проверяем до base64 и построчного разбора: он разложен по строкам
    # и строчный скан выдал бы по предупреждению на каждую скобку.
    if stripped[:1] in ("[", "{"):
        try:
            data = json.loads(stripped)
        except ValueError:
            data = None
        if data is not None:
            links = xray.links_from_text(stripped)
            if len(links) > MAX_LINKS:
                warnings.append(_limit_warning(len(links)))
                links = links[:MAX_LINKS]
            servers, parse_warnings = _servers_from_links(links)
            warnings.extend(parse_warnings)
            return _payload("json", links, servers, warnings)

    # Тело подписки: base64 может быть разбит на строки, и построчный скан
    # принял бы каждый кусок за мусор.
    if _looks_base64(stripped):
        links = xray.links_from_text(normalised)
        if links:
            if len(links) > MAX_LINKS:
                warnings.append(_limit_warning(len(links)))
                links = links[:MAX_LINKS]
            servers, parse_warnings = _servers_from_links(links)
            warnings.extend(parse_warnings)
            return _payload("links", links, servers, warnings)

    links, lines, line_warnings = _scan_lines(normalised)
    warnings.extend(line_warnings)
    if len(links) > MAX_LINKS:
        warnings.append(_limit_warning(len(links)))
        links = links[:MAX_LINKS]
        lines = lines[:MAX_LINKS]
    servers, parse_warnings = _servers_from_links(links, lines)
    warnings.extend(parse_warnings)
    return _payload("links", links, servers, warnings)


def decode_subscription(text) -> list[str]:
    """Ссылки из тела подписки: base64 (с/без padding, CRLF, BOM) или текст.

    Декодирование и рекурсию по base64 делает ``xray.links_from_text``;
    здесь только нормализация переводов строк и BOM.
    """
    return xray.links_from_text(_normalise_text(text))

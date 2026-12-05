"""Готовые шаблоны пользовательских профилей для новичков.

Шаблон — это те же данные, что принимает :func:`custom_profiles.validate`:
``{id, title, description, domains, path, game_filter, tun, ports}``.
``description`` — одна строка для неспециалиста; в профиль она попадает как
``note``.

Каталог только читается: создание профиля из шаблона — дело вызывающего.
"""

from __future__ import annotations

#: Шаблоны по игре или платформе.
TEMPLATES: list[dict] = [
    {
        "id": "cs2",
        "title": "Counter-Strike 2",
        "description": "Counter-Strike 2 — игровые серверы Steam идут напрямую, "
                       "порты UDP 27015–27050 открыты.",
        "domains": ["steampowered.com", "steamcommunity.com"],
        "path": "direct",
        "game_filter": None,
        "tun": False,
        "ports": {"tcp": ["27015-27050"], "udp": ["27015-27050"]},
    },
    {
        "id": "dota2",
        "title": "Dota 2",
        "description": "Dota 2 — матчи и авторизация Steam напрямую, без VPN "
                       "и zapret.",
        "domains": ["steampowered.com", "steamcommunity.com"],
        "path": "direct",
        "game_filter": None,
        "tun": False,
        "ports": {"tcp": ["27015-27050"], "udp": ["27015-27050"]},
    },
    {
        "id": "valorant",
        "title": "Valorant",
        "description": "Valorant — античит требует полного туннеля (TUN), "
                       "игровой UDP идёт через VPN.",
        "domains": ["riotgames.com", "valorant.com", "playvalorant.com"],
        "path": "vpn",
        "game_filter": "udp",
        "tun": True,
        "ports": {"tcp": ["443"], "udp": ["5000-5500"]},
    },
    {
        "id": "roblox",
        "title": "Roblox",
        "description": "Roblox — игровой трафик идёт по UDP, нужен TUN, если "
                       "игровой фильтр не справляется.",
        "domains": ["roblox.com", "rbxcdn.com"],
        "path": "vpn",
        "game_filter": "udp",
        "tun": True,
        "ports": {"tcp": ["443"], "udp": ["1024-65535"]},
    },
    {
        "id": "warframe",
        "title": "Warframe",
        "description": "Warframe — кооперативные матчи через VPN, UDP "
                       "4950–4955 открыт.",
        "domains": ["warframe.com"],
        "path": "vpn",
        "game_filter": None,
        "tun": False,
        "ports": {"tcp": ["443"], "udp": ["4950-4955"]},
    },
    {
        "id": "minecraft",
        "title": "Minecraft",
        "description": "Minecraft — серверы и авторизация Mojang идут "
                       "напрямую, порт TCP 25565 открыт.",
        "domains": ["minecraft.net", "mojang.com"],
        "path": "direct",
        "game_filter": None,
        "tun": False,
        "ports": {"tcp": ["25565", "443"]},
    },
    {
        "id": "steam-downloads",
        "title": "Steam: загрузки",
        "description": "Steam — магазин, сообщество и загрузки идут напрямую, "
                       "мимо VPN: так CDN работает быстрее.",
        "domains": ["steampowered.com", "steamcommunity.com",
                    "steamcontent.com", "steamstatic.com"],
        "path": "direct",
        "game_filter": None,
        "tun": False,
        "ports": {"tcp": ["80", "443"]},
    },
    {
        "id": "twitch-stream",
        "title": "Twitch",
        "description": "Twitch — стримы и чат через VPN-прокси, если zapret не "
                       "справляется с плеером.",
        "domains": ["twitch.tv", "ttvnw.net"],
        "path": "vpn",
        "game_filter": None,
        "tun": False,
        "ports": {"tcp": ["443"]},
    },
    {
        "id": "obs-stream",
        "title": "OBS Studio",
        "description": "OBS Studio — RTMP на порт 1935 идёт только через "
                       "полный туннель (TUN), прокси программа не видит.",
        "domains": [],
        "path": "vpn",
        "game_filter": None,
        "tun": True,
        "ports": {"tcp": ["1935", "443"]},
    },
    {
        "id": "discord-voice",
        "title": "Discord: голос",
        "description": "Discord — голосовой UDP обходит DPI под zapret, TUN и "
                       "VPN для голоса не нужны.",
        "domains": ["discord.com", "discord.gg"],
        "path": "zapret",
        "game_filter": None,
        "tun": False,
        "ports": {"tcp": ["443"], "udp": ["50000-65535"]},
    },
]

_BY_ID: dict[str, dict] = {item["id"]: item for item in TEMPLATES}


def get(template_id) -> dict | None:
    """Шаблон по id или ``None``."""
    return _BY_ID.get(str(template_id or "").strip())


def list_templates() -> list[dict]:
    """Копии шаблонов для панели: без мутаций общего каталога."""
    return [dict(item, domains=list(item["domains"]),
                 ports={key: list(value)
                        for key, value in item["ports"].items()})
            for item in TEMPLATES]

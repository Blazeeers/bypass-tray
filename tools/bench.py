"""Baseline потребления ресурсов треем bypass-tray.

Запускает `python -m bypass_tray` отдельным процессом (без прав
администратора), ждёт прогрев и в течение окна раз в 2 с снимает psutil:
CPU (нормализованный и «сырой»), RSS, потоки, дочерние процессы и их
ресурсы, счётчики дискового ввода-вывода. Пишет CSV в tools\\bench-out\\
и печатает сводку.

Если трей уже запущен (живой tray.pid и cmdline с bypass_tray), новый
экземпляр по защите singleton тихо выйдет, поэтому по умолчанию скрипт
измеряет работающий трей и НЕ убивает его. Свой процесс поднимается
только когда живого трея нет (или явно с --spawn); гасится только он.

Режимы UI (``--ui-web`` / ``--ui-tk``) поднимают TrayApp в своём дочернем
процессе с временным каталогом конфига: singleton (мьютекс + tray.pid) не
касается, работающий трей не трогается и не гасится. Действия, которые пишут
в систему (системный прокси, маршруты, health с лечением, перезапуск Xray),
в дочернем экземпляре выключены — замер не должен менять чужое состояние.

Запуск: .venv\\Scripts\\python.exe tools\\bench.py
        .venv\\Scripts\\python.exe tools\\bench.py --pid 1234
        .venv\\Scripts\\python.exe tools\\bench.py --spawn --duration 60
        .venv\\Scripts\\python.exe tools\\bench.py --ui-web --duration 60
        .venv\\Scripts\\python.exe tools\\bench.py --ui-tk --duration 60
"""

from __future__ import annotations

import argparse
import csv
import os
import shutil
import statistics
import subprocess
import sys
import tempfile
import time
from datetime import datetime
from pathlib import Path

import psutil

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "src"
OUT_DIR = ROOT / "tools" / "bench-out"
TRAY_PID = Path(os.environ.get("APPDATA", "")) / "bypass-tray" / "tray.pid"
MUTEX = "Local\\Blazeeers.BypassTray.v2"


def _cmdline(proc: psutil.Process) -> str:
    try:
        return " ".join(proc.cmdline())
    except (psutil.AccessDenied, psutil.NoSuchProcess, psutil.ZombieProcess):
        return ""


def _is_tray(proc: psutil.Process) -> bool:
    # Подчёркивание отличает модуль bypass_tray от пути «bypass-tray».
    return "bypass_tray" in _cmdline(proc).lower()


def find_running_tray() -> psutil.Process | None:
    """Живой трей: сначала tray.pid, при устаревшем PID — перебор cmdline."""
    try:
        pid = int(TRAY_PID.read_text(encoding="utf-8").strip())
    except (OSError, ValueError):
        pid = None
    if pid:
        try:
            proc = psutil.Process(pid)
            if proc.is_running() and _is_tray(proc):
                return proc
        except psutil.Error:
            pass
    for proc in psutil.process_iter(["name"]):
        try:
            if proc.pid != os.getpid() and _is_tray(proc):
                return proc
        except psutil.Error:
            continue
    return None


def singleton_held() -> bool:
    """Занят ли мьютекс второго экземпляра (может быть унаследованный handle)."""
    if sys.platform != "win32":
        return False
    try:
        import ctypes

        k32 = ctypes.WinDLL("kernel32", use_last_error=True)
        k32.CreateMutexW.restype = ctypes.c_void_p
        handle = k32.CreateMutexW(None, False, MUTEX)
        held = ctypes.get_last_error() == 183
        if handle:
            k32.CloseHandle(ctypes.c_void_p(handle))
        return held
    except Exception:  # noqa: BLE001 — проверка диагностическая, не критична
        return False


def resolve_main(proc: psutil.Process) -> psutil.Process:
    """Главный процесс трея в дереве.

    venv-python.exe — лончер (py.exe): он порождает настоящий python.exe,
    и RSS лончера ~2 МБ. Поэтому берём самый крупный процесс с bypass_tray
    в cmdline, а не обязательно переданный корень.
    """
    candidates = [proc]
    try:
        candidates += proc.children(recursive=True)
    except psutil.Error:
        pass
    best, best_rss = proc, -1
    for cand in candidates:
        if not _is_tray(cand):
            continue
        try:
            rss = cand.memory_info().rss
        except psutil.Error:
            rss = 0
        if rss > best_rss:
            best, best_rss = cand, rss
    return best


def spawn_tray() -> tuple[subprocess.Popen, Path, Path]:
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
    out_path = OUT_DIR / f"bench-app-{stamp}.out.log"
    err_path = OUT_DIR / f"bench-app-{stamp}.err.log"
    env = os.environ.copy()
    env["PYTHONPATH"] = str(SRC) + (
        os.pathsep + env["PYTHONPATH"] if env.get("PYTHONPATH") else "")
    with open(out_path, "w", encoding="utf-8", errors="replace") as fout, \
            open(err_path, "w", encoding="utf-8", errors="replace") as ferr:
        popen = subprocess.Popen(
            [sys.executable, "-m", "bypass_tray"],
            cwd=str(SRC), env=env, stdin=subprocess.DEVNULL,
            stdout=fout, stderr=ferr,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )
    return popen, out_path, err_path


def spawn_ui(engine: str, cfg_dir: Path) -> tuple[subprocess.Popen, Path, Path]:
    """Дочерний TrayApp с временным конфигом: singleton и tray.pid не участвуют."""
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
    out_path = OUT_DIR / f"bench-ui-{engine}-{stamp}.out.log"
    err_path = OUT_DIR / f"bench-ui-{engine}-{stamp}.err.log"
    env = os.environ.copy()
    env["PYTHONPATH"] = str(SRC) + (
        os.pathsep + env["PYTHONPATH"] if env.get("PYTHONPATH") else "")
    with open(out_path, "w", encoding="utf-8", errors="replace") as fout, \
            open(err_path, "w", encoding="utf-8", errors="replace") as ferr:
        popen = subprocess.Popen(
            [sys.executable, str(Path(__file__).resolve()),
             "--_ui-child", engine, "--_config-dir", str(cfg_dir)],
            cwd=str(ROOT), env=env, stdin=subprocess.DEVNULL,
            stdout=fout, stderr=ferr,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )
    return popen, out_path, err_path


def resolve_ui_main(root_pid: int) -> psutil.Process:
    """Главный python-процесс дерева: не webview-хелпер с большим RSS."""
    root = psutil.Process(root_pid)
    try:
        tree = [root] + root.children(recursive=True)
    except psutil.Error:
        tree = [root]
    best, best_rss = root, -1
    for cand in tree:
        try:
            name = cand.name().lower()
            rss = cand.memory_info().rss
        except psutil.Error:
            continue
        if not name.startswith("python"):
            continue
        if rss > best_rss:
            best, best_rss = cand, rss
    return best


def run_ui_child(engine: str, cfg_dir: str) -> int:
    """Дочерний процесс замера: TrayApp напрямую, без singleton-обвязки.

    ``TrayApp.start()`` зовётся в обход ``__main__._run_tray``: мьютекс и
    tray.pid не занимаются, поэтому работающий трей (PID 20612) остаётся
    как есть. Методы, которые пишут в систему или дёргают Xray, глушим:
    иначе пустой временный конфиг заставил бы второй экземпляр выключить
    системный прокси или перезапустить чужой Xray.
    """
    if str(SRC) not in sys.path:
        sys.path.insert(0, str(SRC))
    from bypass_tray import autostart, config, runtime

    config.set_config_dir(Path(cfg_dir))
    runtime.ensure_streams()
    # Иначе start() включит autoconnect по ярлыку автозапуска и полезет в Xray.
    autostart.is_enabled = lambda: False
    from bypass_tray.app import TrayApp

    class _BenchApp(TrayApp):
        def sync_proxy_state(self) -> None:
            pass

        def check_proxy_health(self) -> None:
            pass

        def check_network(self) -> None:
            pass

        def check_all(self, notify: bool = False) -> bool:
            return False

        def set_proxy(self, enable: bool) -> None:
            pass

        def _maybe_health(self) -> None:
            pass

        def _maybe_guard(self) -> None:
            pass

        def _maybe_apply_telegram(self) -> None:
            pass

        def _maybe_tun_startup(self) -> None:
            pass

        def _maybe_droute_startup(self) -> None:
            pass

        def _maybe_game_startup(self) -> None:
            pass

    if engine == "web":
        runtime.enable_dpi_awareness()
    _BenchApp(ui_engine=engine).start()
    return 0


def run_ui_bench(args, engine: str, cpu_count: int) -> int:
    """Окно замера UI-движка в собственном процессе с чистым конфигом."""
    if args.pid:
        print("--pid не сочетается с --ui-web/--ui-tk: UI-замер идёт "
              "только в своём процессе.")
        return 2
    cfg_dir = Path(tempfile.mkdtemp(prefix=f"bypass-bench-{engine}-"))
    popen = out_path = err_path = None
    try:
        print(f"Замер UI «{engine}»: свой TrayApp, конфиг {cfg_dir}")
        popen, out_path, err_path = spawn_ui(engine, cfg_dir)
        code = wait_warmup(popen, args.warmup, err_path)
        if code is not None:
            print(f"Процесс завершился при старте, код {code}.")
            for label, path in (("stdout", out_path), ("stderr", err_path)):
                text = tail(path)
                if text:
                    print(f"--- хвост {label} ---")
                    print(text)
            return 2
        main_proc = resolve_ui_main(popen.pid)
        print(f"Поднялся: PID {main_proc.pid}. Прогрев {args.warmup:.0f} с пройден.")
        stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
        csv_path = OUT_DIR / f"bench-ui-{engine}-{stamp}.csv"
        print(f"Снимаю {args.duration:.0f} с, шаг {args.interval:.0f} с…")
        rows = run_window(main_proc, args.duration, args.interval,
                          csv_path, cpu_count)
        print_summary(rows, args.duration, main_proc)
        print(f"CSV: {csv_path}")
        return 0
    finally:
        if popen is not None:
            # Гасим только дерево собственного процесса; 20612 не в нём.
            try:
                kill_tree(psutil.Process(popen.pid))
                print("Свой экземпляр остановлен (terminate → kill).")
            except psutil.Error as exc:
                print(f"Не удалось остановить свой экземпляр: {exc}")
        shutil.rmtree(cfg_dir, ignore_errors=True)


def tail(path: Path, lines: int = 25) -> str:
    try:
        text = path.read_text(encoding="utf-8", errors="replace").splitlines()
    except OSError:
        return ""
    return "\n".join(text[-lines:])


def wait_warmup(popen: subprocess.Popen, seconds: float,
                err_path: Path) -> int | None:
    """Ждёт прогрев, но сразу возвращает код, если процесс умер."""
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        code = popen.poll()
        if code is not None:
            return code
        time.sleep(0.5)
    return None


def _io(proc: psutil.Process):
    try:
        io = proc.io_counters()
        return io.read_bytes, io.write_bytes, io.read_count, io.write_count
    except (psutil.Error, AttributeError):
        return None


def _prime(procs: list[psutil.Process]) -> None:
    for proc in procs:
        try:
            proc.cpu_percent(interval=None)
        except psutil.Error:
            pass


def _tree(root: psutil.Process) -> list[psutil.Process]:
    try:
        return [root] + root.children(recursive=True)
    except psutil.Error:
        return [root]


def run_window(main: psutil.Process, duration: float, interval: float,
               csv_path: Path, cpu_count: int) -> list[dict]:
    primed: set[int] = set()
    _prime(_tree(main))
    primed.add(main.pid)
    rows: list[dict] = []
    start = time.monotonic()
    while time.monotonic() - start < duration:
        time.sleep(interval)
        elapsed = time.monotonic() - start
        try:
            cpu_raw = main.cpu_percent(interval=None)
            rss = main.memory_info().rss
            threads = main.num_threads()
            children = main.children(recursive=True)
        except psutil.Error:
            break  # процесс закончился — фиксируем то, что есть

        child_cpu_raw = 0.0
        child_rss = 0
        for child in children:
            try:
                child_rss += child.memory_info().rss
            except psutil.Error:
                pass
            if child.pid not in primed:
                try:
                    child.cpu_percent(interval=None)
                except psutil.Error:
                    pass
                primed.add(child.pid)
                continue
            try:
                child_cpu_raw += child.cpu_percent(interval=None)
            except psutil.Error:
                pass

        io = _io(main)
        row = {
            "timestamp": datetime.now().isoformat(timespec="seconds"),
            "elapsed_s": round(elapsed, 1),
            "cpu_norm": round(cpu_raw / cpu_count, 2),
            "cpu_raw": round(cpu_raw, 2),
            "rss_mb": round(rss / 1048576, 1),
            "threads": threads,
            "child_count": len(children),
            "child_cpu_norm": round(child_cpu_raw / cpu_count, 2),
            "child_rss_mb": round(child_rss / 1048576, 1),
            "tree_rss_mb": round((rss + child_rss) / 1048576, 1),
            "write_bytes": io[1] if io else "",
            "read_bytes": io[0] if io else "",
            "write_count": io[3] if io else "",
            "read_count": io[2] if io else "",
        }
        rows.append(row)

    with open(csv_path, "w", encoding="utf-8", newline="") as fh:
        writer = csv.DictWriter(fh, fieldnames=list(rows[0].keys()) if rows else [
            "timestamp", "elapsed_s", "cpu_norm", "cpu_raw", "rss_mb",
            "threads", "child_count", "child_cpu_norm", "child_rss_mb",
            "tree_rss_mb", "write_bytes", "read_bytes", "write_count",
            "read_count"])
        writer.writeheader()
        writer.writerows(rows)
    return rows


def _stat(values: list[float], fn):
    return fn(values) if values else 0.0


def print_summary(rows: list[dict], duration: float, main: psutil.Process) -> None:
    if not rows:
        print("\nНет ни одного сэмпла — процесс завершился слишком рано.")
        return
    cpu_norm = [r["cpu_norm"] for r in rows]
    cpu_raw = [r["cpu_raw"] for r in rows]
    rss = [r["rss_mb"] for r in rows]
    tree = [r["tree_rss_mb"] for r in rows]
    threads = [r["threads"] for r in rows]
    children = [r["child_count"] for r in rows]
    child_rss = [r["child_rss_mb"] for r in rows]
    child_cpu = [r["child_cpu_norm"] for r in rows]

    first_w = next((r["write_bytes"] for r in rows if r["write_bytes"] != ""), None)
    last_w = next((r["write_bytes"] for r in reversed(rows) if r["write_bytes"] != ""), None)
    first_wc = next((r["write_count"] for r in rows if r["write_count"] != ""), None)
    last_wc = next((r["write_count"] for r in reversed(rows) if r["write_count"] != ""), None)
    first_r = next((r["read_bytes"] for r in rows if r["read_bytes"] != ""), None)
    last_r = next((r["read_bytes"] for r in reversed(rows) if r["read_bytes"] != ""), None)

    print("\n" + "=" * 62)
    print(f"Baseline трея: PID {main.pid}, {main.name()}")
    print(f"Окно: {duration:.0f} с, сэмплов: {len(rows)}, шаг 2 с")
    print("=" * 62)
    print(f"CPU (доля всех ядер, %): среднее {_stat(cpu_norm, statistics.mean):.2f}, "
          f"медиана {statistics.median(cpu_norm):.2f}, пик {max(cpu_norm):.2f}")
    print(f"CPU «сырой» (до 100% на ядро): пик {max(cpu_raw):.2f}")
    print(f"RSS: среднее {_stat(rss, statistics.mean):.1f} МБ, "
          f"пик {max(rss):.1f} МБ; дерево пик {max(tree):.1f} МБ")
    print(f"Потоки: среднее {_stat(threads, statistics.mean):.1f}")
    print(f"Дети: среднее {_stat(children, statistics.mean):.2f}, "
          f"макс {int(max(children))}; RSS пик {max(child_rss):.1f} МБ, "
          f"CPU пик {max(child_cpu):.2f}%")
    if first_w is not None and last_w is not None:
        print(f"Диск за окно: запись +{(last_w - first_w) / 1048576:.2f} МБ "
              f"({(last_wc or 0) - (first_wc or 0)} операций), "
              f"чтение +{(last_r - first_r) / 1048576:.2f} МБ")
    else:
        print("Диск за окно: io_counters недоступны для этого процесса")
    print("=" * 62)


def kill_tree(proc: psutil.Process) -> None:
    try:
        children = proc.children(recursive=True)
    except psutil.Error:
        children = []
    for item in children:
        try:
            item.terminate()
        except psutil.Error:
            pass
    try:
        proc.terminate()
    except psutil.Error:
        pass
    _, alive = psutil.wait_procs(children + [proc], timeout=5)
    for item in alive:
        try:
            item.kill()
        except psutil.Error:
            pass
    psutil.wait_procs(alive, timeout=3)


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--pid", type=int, default=0,
                        help="измерить существующий процесс по PID (не убивать)")
    parser.add_argument("--spawn", action="store_true",
                        help="принудительно запустить свой экземпляр")
    parser.add_argument("--warmup", type=float, default=15.0,
                        help="прогрев перед окном, с (по умолчанию 15)")
    parser.add_argument("--duration", type=float, default=90.0,
                        help="длина окна измерений, с (по умолчанию 90)")
    parser.add_argument("--interval", type=float, default=2.0,
                        help="шаг сэмпла, с (по умолчанию 2)")
    ui_group = parser.add_mutually_exclusive_group()
    ui_group.add_argument("--ui-web", action="store_true",
                          help="замерить интерфейс WebView2 в своём процессе")
    ui_group.add_argument("--ui-tk", action="store_true",
                          help="замерить интерфейс Tkinter в своём процессе")
    parser.add_argument("--_ui-child", default="", choices=["", "web", "tk"],
                        help=argparse.SUPPRESS)
    parser.add_argument("--_config-dir", default="", help=argparse.SUPPRESS)
    return parser


def main() -> int:
    try:
        sys.stdout.reconfigure(encoding="utf-8")
    except (AttributeError, ValueError):
        pass
    args = build_parser().parse_args()
    if args._ui_child:
        if not args._config_dir:
            print("Служебный запуск без --_config-dir.")
            return 2
        return run_ui_child(args._ui_child, args._config_dir)
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    cpu_count = psutil.cpu_count(logical=True) or 1

    ui_engine = "web" if args.ui_web else ("tk" if args.ui_tk else "")
    if ui_engine:
        return run_ui_bench(args, ui_engine, cpu_count)

    popen: subprocess.Popen | None = None
    out_path = err_path = None
    mode = "attach"

    if args.pid:
        try:
            main_proc = psutil.Process(args.pid)
        except psutil.Error as exc:
            print(f"Процесс PID {args.pid} недоступен: {exc}")
            return 2
        print(f"Измеряю существующий процесс PID {args.pid}.")
    else:
        live = find_running_tray()
        if args.spawn:
            mode = "spawn"
            if live is not None:
                print(f"Трей уже запущен (PID {live.pid}); --spawn форсирует "
                      "запуск, но singleton, скорее всего, его не пустит.")
        elif live is not None:
            main_proc = live
            print(f"Трей уже запущен (PID {live.pid}) — измеряю его, не убиваю.")
            if singleton_held():
                print("  Мьютекс singleton занят: новый экземпляр вышел бы "
                      "тихо, поэтому свой не поднимаю.")
        else:
            mode = "spawn"

    if mode == "spawn":
        if singleton_held():
            print("Мьютекс singleton занят — второй экземпляр приложения "
                  "выйдет тихо; это ожидаемо, если трей уже работает.")
        print("Запускаю свой экземпляр: python -m bypass_tray (без админа)…")
        popen, out_path, err_path = spawn_tray()
        code = wait_warmup(popen, args.warmup, err_path)
        if code is not None:
            print(f"Процесс завершился при старте, код {code}.")
            print(f"stdout: {out_path}\nstderr: {err_path}")
            err_tail = tail(err_path)
            if err_tail:
                print("--- хвост stderr ---")
                print(err_tail)
            out_tail = tail(out_path)
            if out_tail:
                print("--- хвост stdout ---")
                print(out_tail)
            return 2
        try:
            main_proc = resolve_main(psutil.Process(popen.pid))
        except psutil.Error as exc:
            print(f"Не удалось получить процесс трея: {exc}")
            kill_tree(psutil.Process(popen.pid))
            return 2
        print(f"Трей поднялся: PID {main_proc.pid}. Прогрев {args.warmup:.0f} с пройден.")
    else:
        main_proc = resolve_main(main_proc)
        if args.warmup:
            print(f"Прогрева нет: процесс уже работает (PID {main_proc.pid}).")

    stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
    csv_path = OUT_DIR / f"bench-{stamp}.csv"
    print(f"Снимаю {args.duration:.0f} с, шаг {args.interval:.0f} с…")
    try:
        rows = run_window(main_proc, args.duration, args.interval,
                          csv_path, cpu_count)
    finally:
        if popen is not None:
            # Гасим только собственный экземпляр и его дерево.
            try:
                kill_tree(psutil.Process(popen.pid))
                print("Свой экземпляр остановлен (terminate → kill).")
            except psutil.Error as exc:
                print(f"Не удалось остановить свой экземпляр: {exc}")

    print_summary(rows, args.duration, main_proc)
    print(f"CSV: {csv_path}")
    if err_path is not None:
        err_tail = tail(err_path)
        if err_tail:
            print("--- хвост stderr приложения (последние строки) ---")
            print(err_tail)
    return 0


if __name__ == "__main__":
    sys.exit(main())

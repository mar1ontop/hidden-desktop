from __future__ import annotations

import atexit
import concurrent.futures
import logging
import threading
import time
from typing import Callable, Iterable, List, TypeVar

T = TypeVar("T")
R = TypeVar("R")

_logger = logging.getLogger(__name__)

_POOL: concurrent.futures.ThreadPoolExecutor | None = None
_POOL_LOCK = threading.Lock()
_POOL_WORKERS = 16
_DEFAULT_RESULT_TIMEOUT_SECONDS = 60.0


def _get_pool() -> concurrent.futures.ThreadPoolExecutor:
    global _POOL
    if _POOL is not None:
        return _POOL
    with _POOL_LOCK:
        if _POOL is None:
            _POOL = concurrent.futures.ThreadPoolExecutor(
                max_workers=_POOL_WORKERS,
                thread_name_prefix="nf10-scraper",
            )
            atexit.register(_shutdown_pool)
        return _POOL


def _shutdown_pool() -> None:
    global _POOL
    with _POOL_LOCK:
        if _POOL is not None:
            try:
                _POOL.shutdown(wait=False, cancel_futures=True)
            except TypeError:
                try:
                    _POOL.shutdown(wait=False)
                except Exception:
                    pass
            except Exception:
                pass
            _POOL = None


def parallel_map(
    func: Callable[[T], R],
    items: Iterable[T],
    max_workers: int = 8,
    timeout: float | None = _DEFAULT_RESULT_TIMEOUT_SECONDS,
) -> List[R]:
    items_list = list(items)
    if not items_list:
        return []
    if len(items_list) == 1:
        return [func(items_list[0])]

    workers = max(1, min(int(max_workers or 1), len(items_list), _POOL_WORKERS))
    if len(items_list) <= 2 and workers <= 2:
        return [func(item) for item in items_list]

    pool = _get_pool()
    # The pending cap below already bounds in-flight work to `workers`, so no
    # extra semaphore is needed inside the worker threads.
    func_name = getattr(func, "__name__", type(func).__name__)
    try:
        deadline = None if timeout is None else time.monotonic() + float(timeout)
    except (TypeError, ValueError):
        deadline = None
    pending: set[concurrent.futures.Future] = set()
    order: dict[concurrent.futures.Future, int] = {}
    indexed: List[tuple[int, R]] = []
    index = 0
    while pending or index < len(items_list):
        while index < len(items_list) and len(pending) < workers:
            fut = pool.submit(func, items_list[index])
            pending.add(fut)
            order[fut] = index
            index += 1
        if deadline is None:
            remaining = None
        else:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                break
        done, pending = concurrent.futures.wait(
            pending, timeout=remaining,
            return_when=concurrent.futures.FIRST_COMPLETED,
        )
        for fut in done:
            item_index = order.pop(fut, -1)
            try:
                indexed.append((item_index, fut.result()))
            except Exception as ex:
                _logger.warning("parallel_map %s: item %d failed: %r", func_name, item_index, ex)
    for fut in pending:
        order.pop(fut, None)
        fut.cancel()
    if pending:
        _logger.warning(
            "parallel_map %s: %d item(s) timed out after %ss",
            func_name, len(pending), timeout,
        )
    indexed.sort(key=lambda pair: pair[0])
    return [value for _, value in indexed]

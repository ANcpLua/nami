"""The warehouse of the shop: a logger of its own, and an exception class with a module in front of its name."""
import logging

log = logging.getLogger("warehouse")


class StockMissing(Exception):
    pass


def send(order):
    raise StockMissing(f"Warehouse has no stock record for order {order}")


def send_and_log(order):
    try:
        send(order)
    except StockMissing:
        log.exception("Order %s failed in the warehouse", order)
        raise


def book():
    raise TimeoutError("The carrier did not answer within 4 s")

# /// script
# dependencies = [
#   "opentelemetry-sdk==1.46.2",
#   "opentelemetry-exporter-otlp-proto-http==1.46.2",
#   "opentelemetry-instrumentation-logging==0.67b2",
# ]
# ///
"""A night job that records its exceptions in every way a Python program does: standard logging and spans, sent with
OpenTelemetry. The name of each span says what happens in it."""
import logging

from opentelemetry import trace
from opentelemetry.exporter.otlp.proto.http.log_exporter import OTLPLogExporter
from opentelemetry.exporter.otlp.proto.http.trace_exporter import OTLPSpanExporter
from opentelemetry.instrumentation.logging.handler import LoggingHandler
from opentelemetry.logs import set_logger_provider
from opentelemetry.sdk.logs import LoggerProvider
from opentelemetry.sdk.logs.export import BatchLogRecordProcessor
from opentelemetry.sdk.trace import TracerProvider
from opentelemetry.sdk.trace.export import BatchSpanProcessor

import warehouse

traces, logs = TracerProvider(), LoggerProvider()
traces.add_span_processor(BatchSpanProcessor(OTLPSpanExporter()))
logs.add_log_record_processor(BatchLogRecordProcessor(OTLPLogExporter()))
trace.set_tracer_provider(traces)
set_logger_provider(logs)
logging.getLogger().addHandler(LoggingHandler(logger_provider=logs))
log, tracer = logging.getLogger("shop"), trace.get_tracer("shop")
log.setLevel(logging.DEBUG)

# Each exception is caught and logged, and the job goes on.
with tracer.start_as_current_span("caught"):
    for order in (11, 12):
        try:
            warehouse.send(order)
        except warehouse.StockMissing:
            log.exception("Order %s left out", order)

# Nobody catches it: the span has it, and so has the log.
try:
    with tracer.start_as_current_span("unhandled"):
        try:
            warehouse.send(21)
        except warehouse.StockMissing:
            log.exception("Order %s left out", 21)
            raise
except warehouse.StockMissing:
    pass

# Logged in the warehouse, thrown on, logged again by the shop, and on the span.
try:
    with tracer.start_as_current_span("rethrown"):
        try:
            warehouse.send_and_log(31)
        except warehouse.StockMissing:
            log.exception("Order %s left out", 31)
            raise
except warehouse.StockMissing:
    pass

# Three parcels of one span fail alike.
with tracer.start_as_current_span("parcels"):
    for parcel in (1, 2, 3):
        try:
            warehouse.book()
        except TimeoutError:
            log.exception("Parcel %s was not booked", parcel)

# A line at ERROR without an exception, a warning with one, and one the program itself calls no error.
with tracer.start_as_current_span("lines"):
    log.error("The price list is missing, prices are those of yesterday")
    try:
        warehouse.book()
    except TimeoutError:
        log.warning("Booking failed, trying again", exc_info=True)
    try:
        raise InterruptedError("The customer closed the page")
    except InterruptedError:
        log.debug("Request cancelled", exc_info=True)

# Outside of any span.
try:
    warehouse.send(41)
except warehouse.StockMissing:
    log.exception("Order %s left out", 41)

traces.shutdown()
logs.shutdown()

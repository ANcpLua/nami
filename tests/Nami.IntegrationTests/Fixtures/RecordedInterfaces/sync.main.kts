@file:Repository("https://repo1.maven.org/maven2/")
@file:DependsOn("com.squareup.okhttp3:okhttp-jvm:5.5.1")
@file:DependsOn("io.opentelemetry:opentelemetry-sdk:1.68.0")
@file:DependsOn("io.opentelemetry:opentelemetry-exporter-otlp:1.68.0")
@file:DependsOn("io.opentelemetry.instrumentation:opentelemetry-okhttp-3.0:2.34.0-alpha")

// The synchronisation of a phone, as a Kotlin app does it with OkHttp and OpenTelemetry's instrumentation for it: three
// that work, two that take longer than the phone waits, one while the server cannot be reached.
import io.opentelemetry.api.common.AttributeKey
import io.opentelemetry.api.common.Attributes
import io.opentelemetry.api.trace.propagation.W3CTraceContextPropagator
import io.opentelemetry.context.propagation.ContextPropagators
import io.opentelemetry.exporter.otlp.http.trace.OtlpHttpSpanExporter
import io.opentelemetry.instrumentation.okhttp.v3_0.OkHttpTelemetry
import io.opentelemetry.sdk.OpenTelemetrySdk
import io.opentelemetry.sdk.resources.Resource
import io.opentelemetry.sdk.trace.SdkTracerProvider
import io.opentelemetry.sdk.trace.export.BatchSpanProcessor
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import java.time.Duration

val (api, nami) = args
val exporter = OtlpHttpSpanExporter.builder().setEndpoint("$nami/v1/traces").build()
val provider = SdkTracerProvider.builder()
    .setResource(Resource.getDefault().merge(Resource.create(Attributes.of(
        AttributeKey.stringKey("service.name"), "field-app", AttributeKey.stringKey("service.version"), "5.3.0",
        AttributeKey.stringKey("os.name"), "Android", AttributeKey.stringKey("os.version"), "17"))))
    .addSpanProcessor(BatchSpanProcessor.builder(exporter).build()).build()
val telemetry = OpenTelemetrySdk.builder().setTracerProvider(provider)
    .setPropagators(ContextPropagators.create(W3CTraceContextPropagator.getInstance())).build()
val client = OkHttpTelemetry.builder(telemetry).build().createCallFactory(
    OkHttpClient.Builder().callTimeout(Duration.ofMillis(900)).retryOnConnectionFailure(false).build())

fun sync(address: String, delay: Int) = try {
    client.newCall(Request.Builder().url("$address/api/sync").header("x-delay", delay.toString())
        .post("{}".toRequestBody()).build()).execute().use { println("sync ${it.code}") }
} catch (failure: java.io.IOException) { println("sync failed: $failure") }

repeat(3) { sync(api, 0) }
repeat(2) { sync(api, 1500) }
sync("http://127.0.0.1:1", 0)
provider.shutdown().join(10, java.util.concurrent.TimeUnit.SECONDS)

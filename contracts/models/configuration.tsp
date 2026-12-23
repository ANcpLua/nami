import "../emitters/csharp";
using Nami.Api.Schema.Emit.CSharp;
namespace Nami.Models.Configuration;
@csharpForm("internal static class")
model CollectorConfigurationKeys {
  @environment("NAMI_BIND_ADDRESS") bindAddress?: string;
  @environment("NAMI_PORT") port?: string = "5100";
  @environment("PORT") platformPort?: string;
  @environment("NAMI_PUBLIC_URL") publicUrl?: string;
  @environment("NAMI_SIGN_IN") signIn?: string;
  @environment("NAMI_HOSTED") hosted?: string;
  @environment("NAMI_HOSTED_OPERATOR") hostedOperator?: string;
  @environment("NAMI_HOSTED_CONTACT") hostedContact?: string;
  @environment("NAMI_HOSTED_PROJECT_RECORDS") hostedProjectRecords?: string;
  @environment("NAMI_HOSTED_PROJECT_MB") hostedProjectMegabytes?: string;
  @environment("NAMI_HOSTED_PROJECTS") hostedProjects?: string;
  @environment("NAMI_HOSTED_PROJECTS_PER_DAY") hostedProjectsPerDay?: string;
  @environment("NAMI_HOSTED_STORE_MB") hostedStoreMegabytes?: string;
  @environment("NAMI_HOSTED_CPU_PERCENT") hostedCpuPercent?: string;

  @environment("NAMI_HOSTED_ANSWER_MB_PER_DAY")
  hostedAnswerMegabytesPerDay?: string;

  @environment("NAMI_HOSTED_CALL_SECONDS") hostedCallSeconds?: string;
  @environment("NAMI_HOSTED_IDLE_DAYS") hostedIdleDays?: string;
  @environment("NAMI_HOSTED_REMOVE") hostedRemove?: string;
  @environment("RAILWAY_PUBLIC_DOMAIN") railwayPublicDomain?: string;
  @environment("RAILWAY_REPLICA_REGION") railwayReplicaRegion?: string;
  @environment("FLY_APP_NAME") flyAppName?: string;
  @environment("FLY_REGION") flyRegion?: string;
  @environment("NAMI_READY_FILE") readyFile?: string;
  @environment("NAMI_STOP_BUDGET_SECONDS") stopBudgetSeconds?: string;
  @environment("NAMI_OTLP_PORT") otlpPort?: string;
  @environment("NAMI_GRPC_PORT") grpcPort?: string;
  @environment("NAMI_OTLP_CORS_ALLOWED_ORIGINS") corsAllowedOrigins?: string;
  @environment("NAMI_OTLP_CORS_ALLOWED_HEADERS") corsAllowedHeaders?: string;
  @environment("NAMI_OTLP_AUTH_MODE") authMode?: string;
  @environment("NAMI_OTLP_PROJECT_KEYS") projectKeys?: string;
  @environment("NAMI_RETENTION_DAYS") retentionDays?: string;

  @environment("NAMI_RETENTION_INTERVAL_MINUTES")
  retentionIntervalMinutes?: string;

  @environment("NAMI_STORAGE_MIN_FREE_MB") storageMinimumFreeMegabytes?: string;
  @environment("NAMI_DATA_PATH") dataPath?: string;
  @environment("NAMI_DB_MEMORY_LIMIT") databaseMemoryLimit?: string;
  @environment("NAMI_DB_THREADS") databaseThreads?: string;
  @environment("NAMI_DB_TEMP_DIR") databaseTempDirectory?: string;
}

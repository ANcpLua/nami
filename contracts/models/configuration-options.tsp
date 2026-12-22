import "./configuration.tsp";
using Nami.Api.Schema.Emit.CSharp;

namespace Nami.Models.Configuration.Hosting {
  @csharpForm("internal sealed partial class")
  model CollectorPortOptions {
    @configuredBy(CollectorConfigurationKeys.bindAddress)
    bindAddress: string = "127.0.0.1";

    @configuredBy(CollectorConfigurationKeys.otlpPort)
    @minValue(0)
    @maxValue(65535)
    otlpHttp: int32 = 4318;

    @configuredBy(CollectorConfigurationKeys.grpcPort)
    @minValue(0)
    @maxValue(65535)
    grpc: int32 = 4317;
  }
  @csharpForm("internal sealed partial class")
  model CollectorStopOptions {
    @configuredBy(CollectorConfigurationKeys.stopBudgetSeconds)
    @minValue(1)
    @maxValue(3600)
    budgetSeconds: int32 = 8;
  }
  @csharpForm("internal sealed partial class")
  model CollectorStorageOptions {
    @configuredBy(CollectorConfigurationKeys.dataPath)
    dataPath: string = "nami.duckdb";

    @configuredBy(CollectorConfigurationKeys.databaseMemoryLimit)
    memoryLimit?: string;

    @configuredBy(CollectorConfigurationKeys.databaseThreads)
    @minValue(1)
    @maxValue(2147483647)
    threads?: int32;

    @configuredBy(CollectorConfigurationKeys.databaseTempDirectory)
    tempDirectory?: string;
  }
}
namespace Nami.Models.Configuration.Retention {
  @csharpForm("internal sealed partial class")
  model RetentionOptions {
    @configuredBy(CollectorConfigurationKeys.retentionDays)
    @minValue(0)
    @maxValue(2147483647)
    days: int32 = 30;

    @configuredBy(CollectorConfigurationKeys.retentionIntervalMinutes)
    @minValue(1)
    @maxValue(71582)
    intervalMinutes: int32 = 60;

    @configuredBy(CollectorConfigurationKeys.storageMinimumFreeMegabytes)
    @minValue(0)
    @maxValue(8796093022207)
    storageMinimumFreeMegabytes: int64 = 2048;
  }
}
namespace Nami.Models.Configuration.Hosted {
  /** The limits of the hosted mode (docs/specs/hosted.md), chosen from what projects at their cap were measured to cost. */
  @csharpForm("internal sealed partial class")
  model HostedOptions {
    /** "on" lets strangers create projects of their own on this copy; anything else but "off" is refused. */
    @configuredBy(CollectorConfigurationKeys.hosted)
    mode: string = "off";

    /** Records one project may send in a calendar month (UTC). */
    @configuredBy(CollectorConfigurationKeys.hostedProjectRecords)
    @minValue(1)
    @maxValue(1000000000)
    projectRecords: int64 = 40000;

    /** Megabytes of stored text one project may send in a calendar month: each record with its resource and scope. */
    @configuredBy(CollectorConfigurationKeys.hostedProjectMegabytes)
    @minValue(1)
    @maxValue(1000000)
    projectMegabytes: int64 = 100;

    /** Projects this copy holds at most. */
    @configuredBy(CollectorConfigurationKeys.hostedProjects)
    @minValue(1)
    @maxValue(100000)
    projects: int32 = 5000;

    /** Projects this copy lets people create in a day, all callers together. */
    @configuredBy(CollectorConfigurationKeys.hostedProjectsPerDay)
    @minValue(1)
    @maxValue(100000)
    projectsPerDay: int32 = 100;

    /** Megabytes of the store in use above which nami takes no more telemetry and no more projects. */
    @configuredBy(CollectorConfigurationKeys.hostedStoreMegabytes)
    @minValue(1)
    @maxValue(1000000)
    storeMegabytes: int64 = 4000;

    /** The share of one processor core this copy may use on average; an hour of it can be saved up. */
    @configuredBy(CollectorConfigurationKeys.hostedCpuPercent)
    @minValue(1)
    @maxValue(6400)
    cpuPercent: int32 = 15;

    /** Megabytes of tool answers this copy sends in a day, all projects together. */
    @configuredBy(CollectorConfigurationKeys.hostedAnswerMegabytesPerDay)
    @minValue(1)
    @maxValue(1000000)
    answerMegabytesPerDay: int32 = 500;

    /** Seconds after which a tool call is ended. */
    @configuredBy(CollectorConfigurationKeys.hostedCallSeconds)
    @minValue(1)
    @maxValue(300)
    callSeconds: int32 = 10;

    /**
     * Days after which a project that nobody uses is deleted with everything in it. Sending alone keeps one for a limited
     * time (docs/specs/hosted.md, "When a project goes").
     */
    @configuredBy(CollectorConfigurationKeys.hostedIdleDays)
    @minValue(1)
    @maxValue(3650)
    idleDays: int32 = 30;

    /** Ids of projects the operator deletes at the next start, separated by commas. */
    @configuredBy(CollectorConfigurationKeys.hostedRemove)
    remove?: string;
  }
}
namespace Nami.Models.Configuration.Cors {
  @csharpForm("internal sealed partial class")
  model OtlpCorsOptions {
    @configuredBy(CollectorConfigurationKeys.corsAllowedOrigins)
    allowedOrigins?: string;

    @configuredBy(CollectorConfigurationKeys.corsAllowedHeaders)
    allowedHeaders?: string;
  }
}
namespace Nami.Models.Configuration.Auth {
  @csharpEnum("int", true)
  enum ApiKeyRoles {
    none: 0,
    ingest: 1,
    read: 2,
  }
  @csharpForm("internal sealed record")
  model ProjectApiKey {
    projectId: string;
    apiKey: string;
    roles: ApiKeyRoles;
  }
  @csharpForm("internal sealed partial class")
  model OtlpApiKeyOptions {
    @configuredBy(CollectorConfigurationKeys.authMode)
    authMode: string = "Unsecured";

    @configuredBy(CollectorConfigurationKeys.projectKeys)
    projectKeys?: string;

    @csharpSetter("internal set")
    keys: ProjectApiKey[] = #[];
  }
}

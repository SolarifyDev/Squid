using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.ProjectTriggers.Catalog;

public sealed class ScheduledDeploymentTriggerTypeDescriptor : IProjectTriggerTypeDescriptor
{
    private static readonly string[] Weekdays = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];
    private static readonly string[] ScheduleTypes = ["Daily", "DaysPerMonth", "CronExpression"];
    private static readonly string[] DailyIntervals = ["Once", "Hours", "Minutes"];
    private static readonly string[] MonthlyOns = ["SpecificDate", "SpecificDayOfWeek"];
    private static readonly string[] WeekdayOrdinals = ["First", "Second", "Third", "Fourth", "Last"];

    private static readonly IReadOnlyList<ProjectTriggerTypeSpec> Specs = BuildAll();

    public string TriggerType => ProjectTriggerTypes.Scheduled;

    public IReadOnlyList<ProjectTriggerTypeSpec> DescribeAll() => Specs;

    private static IReadOnlyList<ProjectTriggerTypeSpec> BuildAll() =>
    [
        BuildSpec(
            actionType: ProjectTriggerActions.DeployLatestRelease,
            displayName: "Scheduled: Deploy Latest Release from Environment",
            summary: "On a schedule, promote the latest successful release from a source environment to a destination environment.",
            requiredPermissions: ["ProjectEdit", "ProjectView", "DeploymentCreate", "DeploymentView", "EnvironmentView"],
            constraints:
            [
                "Requires schemaVersion = 1.",
                "sourceEnvironmentId and destinationEnvironmentId must be positive environment IDs in the project's space.",
                "channelId is optional; when provided, it must be a positive channel ID belonging to the project.",
                "timeZoneId must be a valid system or IANA time zone ID.",
                "schedule must specify type as Daily, DaysPerMonth, or CronExpression with matching fields.",
                "Unknown JSON properties in configuration are rejected."
            ],
            actionFields:
            [
                Field("channelId", "integer", ProjectTriggerFieldRequirement.Optional, help: "Optional channel ID belonging to the project. When omitted, matches the latest successful deployment across channels."),
                Field("sourceEnvironmentId", "integer", ProjectTriggerFieldRequirement.Always, help: "Positive source environment ID whose latest successful deployment provides the baseline release."),
                Field("destinationEnvironmentId", "integer", ProjectTriggerFieldRequirement.Always, help: "Positive destination environment ID to deploy to."),
                Field("shouldRedeploy", "boolean", ProjectTriggerFieldRequirement.Optional, defaultValue: "false", help: "When false or omitted, skips if the destination environment already has the selected release.")
            ],
            schema: BuildSchema(
                requiredProperties: ["schemaVersion", "sourceEnvironmentId", "destinationEnvironmentId", "timeZoneId", "schedule"],
                includeChannelId: true,
                includeSourceEnvironmentId: true,
                includeShouldRedeploy: true),
            examples: BuildExamples(includeChannelId: false, includeSourceEnvironmentId: true, includeShouldRedeploy: true)),

        BuildSpec(
            actionType: ProjectTriggerActions.DeployNewRelease,
            displayName: "Scheduled: Deploy New Release",
            summary: "On a schedule, create a new release in a channel using latest packages and deploy it to a destination environment.",
            requiredPermissions: ["ProjectEdit", "ProjectView", "ReleaseCreate", "DeploymentCreate"],
            constraints:
            [
                "Requires schemaVersion = 1.",
                "channelId is required and must belong to the project.",
                "destinationEnvironmentId is required and must be a positive environment ID in the project's space.",
                "sourceEnvironmentId and shouldRedeploy must be omitted (null) for DeployNewRelease.",
                "timeZoneId must be a valid system or IANA time zone ID.",
                "schedule must specify type as Daily, DaysPerMonth, or CronExpression with matching fields.",
                "Unknown JSON properties in configuration are rejected."
            ],
            actionFields:
            [
                Field("channelId", "integer", ProjectTriggerFieldRequirement.Always, help: "Positive channel ID belonging to the project."),
                Field("sourceEnvironmentId", "integer", ProjectTriggerFieldRequirement.Forbidden, help: "Must be omitted or null for DeployNewRelease."),
                Field("destinationEnvironmentId", "integer", ProjectTriggerFieldRequirement.Always, help: "Positive destination environment ID to deploy the new release to."),
                Field("shouldRedeploy", "boolean", ProjectTriggerFieldRequirement.Forbidden, help: "Must be omitted or null for DeployNewRelease."),
                Field("useDefaultReleaseVersioning", "boolean", ProjectTriggerFieldRequirement.Optional, defaultValue: "false", help: "Set to true to explicitly opt into Squid's default numeric patch-increment versioning on a project imported with an Octopus versioning strategy.")
            ],
            schema: BuildSchema(
                requiredProperties: ["schemaVersion", "channelId", "destinationEnvironmentId", "timeZoneId", "schedule"],
                includeChannelId: true,
                includeSourceEnvironmentId: false,
                includeShouldRedeploy: false,
                includeUseDefaultReleaseVersioning: true),
            examples: BuildExamples(includeChannelId: true, includeSourceEnvironmentId: false, includeShouldRedeploy: false)),

        BuildSpec(
            actionType: ProjectTriggerActions.DeployLatestReleaseToEnvironment,
            displayName: "Scheduled: Deploy Latest Release in Channel",
            summary: "On a schedule, deploy the latest release of a channel to a first-phase destination environment.",
            requiredPermissions: ["ProjectEdit", "ProjectView", "ReleaseView", "DeploymentCreate", "DeploymentView", "EnvironmentView"],
            constraints:
            [
                "Requires schemaVersion = 1.",
                "channelId is required and must belong to the project.",
                "destinationEnvironmentId must be in the first phase of the channel's lifecycle.",
                "sourceEnvironmentId must be omitted (null) for DeployLatestReleaseToEnvironment.",
                "timeZoneId must be a valid system or IANA time zone ID.",
                "schedule must specify type as Daily, DaysPerMonth, or CronExpression with matching fields.",
                "Unknown JSON properties in configuration are rejected."
            ],
            actionFields:
            [
                Field("channelId", "integer", ProjectTriggerFieldRequirement.Always, help: "Positive channel ID belonging to the project."),
                Field("sourceEnvironmentId", "integer", ProjectTriggerFieldRequirement.Forbidden, help: "Must be omitted or null for DeployLatestReleaseToEnvironment."),
                Field("destinationEnvironmentId", "integer", ProjectTriggerFieldRequirement.Always, help: "Positive environment ID in the first phase of the channel lifecycle."),
                Field("shouldRedeploy", "boolean", ProjectTriggerFieldRequirement.Optional, defaultValue: "false", help: "When false or omitted, skips if the destination environment already has the latest release.")
            ],
            schema: BuildSchema(
                requiredProperties: ["schemaVersion", "channelId", "destinationEnvironmentId", "timeZoneId", "schedule"],
                includeChannelId: true,
                includeSourceEnvironmentId: false,
                includeShouldRedeploy: true),
            examples: BuildExamples(includeChannelId: true, includeSourceEnvironmentId: false, includeShouldRedeploy: true))
    ];

    private static ProjectTriggerTypeSpec BuildSpec(
        string actionType,
        string displayName,
        string summary,
        IReadOnlyList<string> requiredPermissions,
        IReadOnlyList<string> constraints,
        IReadOnlyList<ProjectTriggerConfigFieldSpec> actionFields,
        JsonElement schema,
        IReadOnlyList<ProjectTriggerConfigExampleDto> examples)
    {
        var fields = new List<ProjectTriggerConfigFieldSpec>
        {
            Field("schemaVersion", "integer", ProjectTriggerFieldRequirement.Always, allowedValues: ["1"], help: "Configuration schema version. Must be 1.")
        };
        fields.AddRange(actionFields);
        fields.Add(Field("timeZoneId", "string", ProjectTriggerFieldRequirement.Always, help: "System or IANA time zone identifier (e.g. 'UTC', 'Asia/Shanghai', 'America/New_York')."));
        fields.AddRange(ScheduleFields());

        return new ProjectTriggerTypeSpec
        {
            TriggerType = ProjectTriggerTypes.Scheduled,
            ActionType = actionType,
            DisplayName = displayName,
            Summary = summary,
            SchemaVersion = 1,
            RequiredPermissions = requiredPermissions,
            Constraints = constraints,
            Fields = fields,
            ConfigurationSchema = schema,
            Example = examples[0].Configuration,
            Examples = examples
        };
    }

    private static IEnumerable<ProjectTriggerConfigFieldSpec> ScheduleFields() =>
    [
        Field("schedule", "object", ProjectTriggerFieldRequirement.Always, help: "Polymorphic schedule object discriminated by schedule.type."),
        Field("schedule.type", "string", ProjectTriggerFieldRequirement.Always, allowedValues: ScheduleTypes, help: "Schedule kind: Daily, DaysPerMonth, or CronExpression."),
        Field("schedule.daysOfWeek", "string[]", ProjectTriggerFieldRequirement.When, requiredWhen: "schedule.type=Daily", allowedValues: Weekdays, help: "Non-empty distinct weekday names for a Daily schedule."),
        Field("schedule.interval", "string", ProjectTriggerFieldRequirement.When, requiredWhen: "schedule.type=Daily", allowedValues: DailyIntervals, help: "Daily cadence: Once (uses startTime) or Hours/Minutes (uses every, runAfter, runUntil)."),
        Field("schedule.startTime", "string", ProjectTriggerFieldRequirement.When, requiredWhen: "schedule.type=Daily,schedule.interval=Once|schedule.type=DaysPerMonth", help: "Local wall time formatted as HH:mm or HH:mm:ss. Forbidden when Daily interval is Hours or Minutes."),
        Field("schedule.every", "integer", ProjectTriggerFieldRequirement.Optional, help: "Positive repeat interval (>= 1, defaults to 1 when omitted) for Daily Hours or Minutes schedules. Forbidden when interval is Once."),
        Field("schedule.runAfter", "string", ProjectTriggerFieldRequirement.When, requiredWhen: "schedule.type=Daily,schedule.interval=Hours|Minutes", help: "Window start time (HH:mm or HH:mm:ss) for Daily Hours or Minutes schedules."),
        Field("schedule.runUntil", "string", ProjectTriggerFieldRequirement.When, requiredWhen: "schedule.type=Daily,schedule.interval=Hours|Minutes", help: "Window end time (HH:mm or HH:mm:ss, >= runAfter) for Daily Hours or Minutes schedules."),
        Field("schedule.on", "string", ProjectTriggerFieldRequirement.When, requiredWhen: "schedule.type=DaysPerMonth", allowedValues: MonthlyOns, help: "Monthly matching mode: SpecificDate or SpecificDayOfWeek."),
        Field("schedule.date", "string", ProjectTriggerFieldRequirement.When, requiredWhen: "schedule.type=DaysPerMonth,schedule.on=SpecificDate", help: "Day of month ('1'..'31') or 'Last'. Forbidden when schedule.on=SpecificDayOfWeek."),
        Field("schedule.dayOfWeekOrdinal", "string", ProjectTriggerFieldRequirement.When, requiredWhen: "schedule.type=DaysPerMonth,schedule.on=SpecificDayOfWeek", allowedValues: WeekdayOrdinals, help: "Ordinal occurrence of the weekday in the month. Forbidden when schedule.on=SpecificDate."),
        Field("schedule.dayOfWeek", "string", ProjectTriggerFieldRequirement.When, requiredWhen: "schedule.type=DaysPerMonth,schedule.on=SpecificDayOfWeek", allowedValues: Weekdays, help: "Target weekday name for ordinal monthly schedule. Forbidden when schedule.on=SpecificDate."),
        Field("schedule.expression", "string", ProjectTriggerFieldRequirement.When, requiredWhen: "schedule.type=CronExpression", help: "6-field (sec min hour dom month dow) or 7-field (with year) cron expression evaluated in timeZoneId.")
    ];

    private static JsonElement BuildSchema(
        string[] requiredProperties,
        bool includeChannelId,
        bool includeSourceEnvironmentId,
        bool includeShouldRedeploy,
        bool includeUseDefaultReleaseVersioning = false)
    {
        var properties = new JsonObject
        {
            ["schemaVersion"] = new JsonObject { ["type"] = "integer", ["enum"] = new JsonArray(1) }
        };

        if (includeChannelId) properties["channelId"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 };
        if (includeSourceEnvironmentId) properties["sourceEnvironmentId"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 };

        properties["destinationEnvironmentId"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 };

        if (includeShouldRedeploy) properties["shouldRedeploy"] = new JsonObject { ["type"] = "boolean", ["default"] = false };
        if (includeUseDefaultReleaseVersioning) properties["useDefaultReleaseVersioning"] = new JsonObject { ["type"] = "boolean", ["default"] = false };

        properties["timeZoneId"] = new JsonObject { ["type"] = "string" };
        properties["schedule"] = new JsonObject
        {
            ["type"] = "object",
            ["description"] = "Polymorphic schedule discriminated by type; only supply fields belonging to the chosen schedule.type and Daily interval.",
            ["required"] = new JsonArray("type"),
            ["properties"] = new JsonObject
            {
                ["type"] = new JsonObject { ["type"] = "string", ["enum"] = ToArray(ScheduleTypes) },
                ["daysOfWeek"] = new JsonObject { ["type"] = "array", ["minItems"] = 1, ["uniqueItems"] = true, ["items"] = new JsonObject { ["type"] = "string", ["enum"] = ToArray(Weekdays) } },
                ["interval"] = new JsonObject { ["type"] = "string", ["enum"] = ToArray(DailyIntervals) },
                ["every"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 },
                ["startTime"] = new JsonObject { ["type"] = "string", ["description"] = "HH:mm or HH:mm:ss" },
                ["runAfter"] = new JsonObject { ["type"] = "string", ["description"] = "HH:mm or HH:mm:ss" },
                ["runUntil"] = new JsonObject { ["type"] = "string", ["description"] = "HH:mm or HH:mm:ss" },
                ["on"] = new JsonObject { ["type"] = "string", ["enum"] = ToArray(MonthlyOns) },
                ["date"] = new JsonObject { ["type"] = "string", ["description"] = "1..31 or Last" },
                ["dayOfWeekOrdinal"] = new JsonObject { ["type"] = "string", ["enum"] = ToArray(WeekdayOrdinals) },
                ["dayOfWeek"] = new JsonObject { ["type"] = "string", ["enum"] = ToArray(Weekdays) },
                ["expression"] = new JsonObject { ["type"] = "string", ["description"] = "6-field or 7-field cron expression with seconds" }
            },
            ["additionalProperties"] = false
        };

        return JsonSerializer.SerializeToElement(new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = ToArray(requiredProperties),
            ["additionalProperties"] = false
        });
    }

    private static IReadOnlyList<ProjectTriggerConfigExampleDto> BuildExamples(
        bool includeChannelId,
        bool includeSourceEnvironmentId,
        bool includeShouldRedeploy) =>
    [
        new("Daily once", "Run every weekday at 09:00 UTC.", BuildConfig(includeChannelId, includeSourceEnvironmentId, includeShouldRedeploy, new JsonObject
        {
            ["type"] = "Daily",
            ["daysOfWeek"] = new JsonArray("Monday", "Tuesday", "Wednesday", "Thursday", "Friday"),
            ["interval"] = "Once",
            ["startTime"] = "09:00"
        })),
        new("Daily hourly window", "Run every 2 hours between 08:00 and 18:00 on weekdays.", BuildConfig(includeChannelId, includeSourceEnvironmentId, includeShouldRedeploy, new JsonObject
        {
            ["type"] = "Daily",
            ["daysOfWeek"] = new JsonArray("Monday", "Wednesday", "Friday"),
            ["interval"] = "Hours",
            ["every"] = 2,
            ["runAfter"] = "08:00",
            ["runUntil"] = "18:00"
        })),
        new("Monthly specific date", "Run on the last day of each month at 23:30 UTC.", BuildConfig(includeChannelId, includeSourceEnvironmentId, includeShouldRedeploy, new JsonObject
        {
            ["type"] = "DaysPerMonth",
            ["on"] = "SpecificDate",
            ["date"] = "Last",
            ["startTime"] = "23:30"
        })),
        new("Monthly ordinal weekday", "Run on the first Monday of each month at 07:00 UTC.", BuildConfig(includeChannelId, includeSourceEnvironmentId, includeShouldRedeploy, new JsonObject
        {
            ["type"] = "DaysPerMonth",
            ["on"] = "SpecificDayOfWeek",
            ["dayOfWeekOrdinal"] = "First",
            ["dayOfWeek"] = "Monday",
            ["startTime"] = "07:00"
        })),
        new("Cron expression", "Run at 02:15:00 UTC every day using a 6-field cron expression.", BuildConfig(includeChannelId, includeSourceEnvironmentId, includeShouldRedeploy, new JsonObject
        {
            ["type"] = "CronExpression",
            ["expression"] = "0 15 2 * * *"
        }))
    ];

    private static JsonElement BuildConfig(
        bool includeChannelId,
        bool includeSourceEnvironmentId,
        bool includeShouldRedeploy,
        JsonObject schedule)
    {
        var config = new JsonObject
        {
            ["schemaVersion"] = 1
        };

        if (includeChannelId) config["channelId"] = 1;
        if (includeSourceEnvironmentId) config["sourceEnvironmentId"] = 1;

        config["destinationEnvironmentId"] = includeSourceEnvironmentId ? 2 : 1;

        if (includeShouldRedeploy) config["shouldRedeploy"] = false;

        config["timeZoneId"] = "UTC";
        config["schedule"] = schedule;

        return JsonSerializer.SerializeToElement(config);
    }

    private static ProjectTriggerConfigFieldSpec Field(
        string path,
        string type,
        ProjectTriggerFieldRequirement required,
        string requiredWhen = null,
        string defaultValue = null,
        IReadOnlyList<string> allowedValues = null,
        string help = null) => new()
    {
        Path = path,
        Type = type,
        Required = required,
        RequiredWhen = requiredWhen,
        Default = defaultValue,
        AllowedValues = allowedValues,
        Help = help
    };

    private static JsonArray ToArray(IEnumerable<string> values)
    {
        var array = new JsonArray();

        foreach (var value in values) array.Add(value);

        return array;
    }
}

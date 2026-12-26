using Squid.Message.Enums;

namespace Squid.Core.Persistence.Entities.Deployments;

/// <summary>
/// Who reaches a project that does not simply follow the access of its space; a project without a row does. The row outlives its project: releases, deployments, tasks and events stay when a project
/// is deleted, and deleting it must not show them to more people.
/// </summary>
public class ProjectAccessSetting : IEntity
{
    public int ProjectId { get; set; }

    public int SpaceId { get; set; }

    public ProjectAccess Access { get; set; }
}

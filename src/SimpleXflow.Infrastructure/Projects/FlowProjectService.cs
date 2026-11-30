using Microsoft.EntityFrameworkCore;
using SimpleXflow.Application.Abstractions;
using SimpleXflow.Application.Projects;
using SimpleXflow.Domain.Projects;
using SimpleXflow.Domain.Workspaces;
using SimpleXflow.Infrastructure.Persistence;
using SimpleXflow.Infrastructure.Workspaces;

namespace SimpleXflow.Infrastructure.Projects;

public sealed class FlowProjectService(ApplicationDbContext dbContext, ITenantContext tenantContext) : IFlowProjectService
{
    private readonly WorkspaceAccess access = new(dbContext, tenantContext);

    public async Task<IReadOnlyList<ProjectSummary>> GetProjectsAsync(CancellationToken cancellationToken = default)
    {
        using var operation = await dbContext.EnterOperationAsync(cancellationToken);
        EnsureTenant();
        var models = await dbContext.Projects.AsNoTracking().Select(model => new ProjectSummary(model.Id, model.Name, model.UpdatedUtc,
            model.WorkspaceProjectId,
            dbContext.WorkspaceProjects.Where(project => project.Id == model.WorkspaceProjectId).Select(project => (Guid?)project.WorkspaceId).FirstOrDefault(),
            model.FolderPath, model.Revision)).ToListAsync(cancellationToken);
        return models.OrderByDescending(model => model.UpdatedUtc).ToList();
    }

    public Task<Guid> DuplicateProjectAsync(Guid id, long expectedRevision, CancellationToken cancellationToken = default) =>
        dbContext.InWorkspaceTransactionAsync(async () =>
        {
            var source = await EditableModelAsync(id, cancellationToken, includeAttachments: true);
            CheckRevision(source, expectedRevision);
            const string suffix = " (copy)";
            var name = source.Name[..Math.Min(source.Name.Length, 240 - suffix.Length)] + suffix;
            var request = new CreateProjectRequest(name, source.BpmnXml, source.LogicXml, source.WorkspaceProjectId, source.FolderPath);
            return await AddProjectAsync(request, source.TenantId, source.Attachments, cancellationToken);
        }, cancellationToken);

    public async Task<ProjectDetail?> GetProjectAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var operation = await dbContext.EnterOperationAsync(cancellationToken);
        return await GetProjectCoreAsync(id, cancellationToken);
    }

    private async Task<ProjectDetail?> GetProjectCoreAsync(Guid id, CancellationToken cancellationToken)
    {
        EnsureTenant();
        var model = await dbContext.Projects.AsNoTracking().SingleOrDefaultAsync(model => model.Id == id, cancellationToken);
        if (model is null) return null;
        var (workspaceId, role) = await ModelRoleAsync(model, cancellationToken);
        var canUndo = await dbContext.ProjectVersions.AnyAsync(version => version.FlowProjectId == id, cancellationToken)
            || !string.IsNullOrWhiteSpace(model.PreviousBpmnXml);
        return new(model.Id, model.Name, model.BpmnXml, model.LogicXml, canUndo, model.CreatedUtc, model.UpdatedUtc,
            model.WorkspaceProjectId, workspaceId, model.FolderPath, model.Revision, WorkspaceAccess.CanEdit(role), WorkspaceAccess.CanManage(role), model.LastEditedBy);
    }

    public async Task<Guid> CreateProjectAsync(CreateProjectRequest request, CancellationToken cancellationToken = default)
    {
        using var operation = await dbContext.EnterOperationAsync(cancellationToken);
        EnsureTenant();
        var ownerTenantId = tenantContext.TenantId;
        var targetProjectId = request.WorkspaceProjectId;
        if (targetProjectId is null && tenantContext.UserId is not null)
            targetProjectId = await EnsureDefaultContainerAsync(cancellationToken);
        if (targetProjectId is { } containerId)
        {
            var container = await dbContext.WorkspaceProjects.AsNoTracking().SingleOrDefaultAsync(project => project.Id == containerId, cancellationToken)
                ?? throw new InvalidOperationException("The project is unavailable.");
            WorkspaceAccess.RequireEdit(await access.RoleAsync(container.WorkspaceId, cancellationToken));
            ownerTenantId = await dbContext.Workspaces.Where(workspace => workspace.Id == container.WorkspaceId).Select(workspace => workspace.OrganizationId).SingleAsync(cancellationToken);
        }
        return await AddProjectAsync(request with { WorkspaceProjectId = targetProjectId }, ownerTenantId, [], cancellationToken);
    }

    private async Task<Guid> AddProjectAsync(CreateProjectRequest request, Guid ownerTenantId,
        IReadOnlyCollection<ProjectAttachment> attachments, CancellationToken cancellationToken)
    {
        var folderPath = WorkspaceAccess.FolderPath(request.FolderPath);
        var name = await AvailableNameAsync(request.Name, ownerTenantId, request.WorkspaceProjectId, folderPath, cancellationToken);
        var model = new FlowProject(ownerTenantId, name, request.BpmnXml)
        {
            WorkspaceProjectId = request.WorkspaceProjectId,
            FolderPath = folderPath,
            LastEditedBy = await ActorNameAsync(cancellationToken)
        };
        model.UpdateModel(request.BpmnXml, request.LogicXml);
        dbContext.Projects.Add(model);
        dbContext.AuthorizeModelWrite(model.Id);
        foreach (var attachment in attachments)
            dbContext.ProjectAttachments.Add(new ProjectAttachment(ownerTenantId, model.Id, attachment.FileName, attachment.ContentType, attachment.Content));
        if (model.WorkspaceProjectId.HasValue) await AddSnapshotAsync(model, "Created", null, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        return model.Id;
    }

    public async Task<long> UpdateProjectAsync(Guid id, UpdateProjectRequest request, CancellationToken cancellationToken = default)
    {
        using var operation = await dbContext.EnterOperationAsync(cancellationToken);
        var model = await EditableModelAsync(id, cancellationToken);
        CheckRevision(model, request.ExpectedRevision);
        var folder = request.FolderPath is null ? model.FolderPath : WorkspaceAccess.FolderPath(request.FolderPath);
        var name = await ValidateNameAsync(model, request.Name, folder, cancellationToken);
        return await UpdateModelAsync(model, name, request.BpmnXml, request.LogicXml, folder, cancellationToken);
    }

    public async Task<long> RenameProjectAsync(Guid id, string name, long expectedRevision, CancellationToken cancellationToken = default)
    {
        using var operation = await dbContext.EnterOperationAsync(cancellationToken);
        var model = await EditableModelAsync(id, cancellationToken);
        CheckRevision(model, expectedRevision);
        var newName = await ValidateNameAsync(model, name, model.FolderPath, cancellationToken);
        if (model.Name == newName) return model.Revision;
        model.Rename(newName);
        return await SaveRevisionAsync(model, "Renamed", cancellationToken);
    }

    public async Task<(string Name, long Revision)> ApplyTemplateAsync(Guid id, ProjectSample sample, long expectedRevision, CancellationToken cancellationToken = default)
    {
        using var operation = await dbContext.EnterOperationAsync(cancellationToken);
        var model = await EditableModelAsync(id, cancellationToken);
        CheckRevision(model, expectedRevision);
        var name = await AvailableNameAsync(sample.Name, model.TenantId, model.WorkspaceProjectId, model.FolderPath, cancellationToken, id);
        var revision = await UpdateModelAsync(model, name, sample.BpmnXml, sample.LogicXml, model.FolderPath, cancellationToken);
        return (name, revision);
    }

    private async Task<long> UpdateModelAsync(FlowProject model, string name, string xml, string? logicXml, string folder, CancellationToken cancellationToken)
    {
        var logic = string.IsNullOrWhiteSpace(logicXml) ? null : logicXml.Trim();
        if (model.Name == name && model.BpmnXml == xml.Trim() && model.LogicXml == logic && model.FolderPath == folder) return model.Revision;
        model.UpdateProject(name, xml, logicXml);
        model.FolderPath = folder;
        return await SaveRevisionAsync(model, "Autosave", cancellationToken);
    }

    private async Task<long> SaveRevisionAsync(FlowProject model, string label, CancellationToken cancellationToken)
    {
        model.Revision++;
        model.LastEditedBy = await ActorNameAsync(cancellationToken);
        if (model.WorkspaceProjectId.HasValue) await AddSnapshotAsync(model, label, null, cancellationToken);
        await SaveModelAsync(cancellationToken);
        return model.Revision;
    }

    public async Task UndoProjectAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var operation = await dbContext.EnterOperationAsync(cancellationToken);
        var model = await EditableModelAsync(id, cancellationToken);
        if (model.WorkspaceProjectId.HasValue) throw new InvalidOperationException("Restore a version from history so the collaboration history is preserved.");
        await dbContext.Entry(model).Collection(project => project.Versions).LoadAsync(cancellationToken);
        var existing = model.Versions.ToList();
        model.UndoLastChange();
        dbContext.ProjectVersions.RemoveRange(existing.Where(version => !model.Versions.Any(remaining => remaining.Id == version.Id)));
        model.Revision++;
        await SaveModelAsync(cancellationToken);
    }

    public async Task DeleteProjectAsync(Guid id, long expectedRevision, CancellationToken cancellationToken = default)
    {
        using var operation = await dbContext.EnterOperationAsync(cancellationToken);
        var model = await EditableModelAsync(id, cancellationToken, manage: true);
        CheckRevision(model, expectedRevision);
        dbContext.Projects.Remove(model);
        await SaveModelAsync(cancellationToken);
    }

    public Task<long> MoveProjectAsync(Guid id, Guid targetProjectId, string targetFolder, long expectedRevision, CancellationToken cancellationToken = default) =>
        dbContext.InWorkspaceTransactionAsync(async () =>
        {
            EnsureTenant();
            var model = await dbContext.Projects.SingleOrDefaultAsync(item => item.Id == id, cancellationToken)
                ?? throw new InvalidOperationException("The requested model is unavailable.");
            var (sourceWorkspace, sourceRole) = await ModelRoleAsync(model, cancellationToken);
            WorkspaceAccess.RequireEdit(sourceRole);
            var target = await (from project in dbContext.WorkspaceProjects
                                join workspace in dbContext.Workspaces on project.WorkspaceId equals workspace.Id
                                where project.Id == targetProjectId
                                select new { workspace.Id, workspace.OrganizationId }).SingleOrDefaultAsync(cancellationToken)
                ?? throw new InvalidOperationException("The destination project is unavailable.");
            var changesWorkspace = sourceWorkspace != target.Id;
            if (changesWorkspace)
            {
                WorkspaceAccess.RequireManage(sourceRole);
                WorkspaceAccess.RequireEdit(await access.RoleAsync(target.Id, cancellationToken));
            }
            CheckRevision(model, expectedRevision);
            var folder = WorkspaceAccess.FolderPath(targetFolder);
            if (model.WorkspaceProjectId == targetProjectId && model.FolderPath == folder) return model.Revision;
            if (await NameExistsAsync(target.OrganizationId, targetProjectId, folder, model.Name, id, cancellationToken))
                throw new InvalidOperationException("A model with this name already exists in the destination folder.");

            if (changesWorkspace)
            {
                // Work packages and their assignees belong to their original workspace.
                await dbContext.WorkPackages.Where(item => item.ModelId == id && item.WorkspaceId == sourceWorkspace)
                    .ExecuteUpdateAsync(set => set.SetProperty(item => item.ModelId, (Guid?)null), cancellationToken);
                await dbContext.ModelEditingPresences.Where(item => item.ModelId == id).ExecuteDeleteAsync(cancellationToken);
            }
            dbContext.AuthorizeModelWrite(id);
            model.MoveTo(targetProjectId, folder);
            var revision = await SaveRevisionAsync(model, "Moved", cancellationToken);
            if (model.TenantId != target.OrganizationId)
            {
                // Transfer the aggregate without reading attachment blobs or historical diagrams.
                await dbContext.Projects.Where(item => item.Id == id)
                    .ExecuteUpdateAsync(set => set.SetProperty(item => item.TenantId, target.OrganizationId), cancellationToken);
                await dbContext.ProjectVersions.Where(item => item.FlowProjectId == id)
                    .ExecuteUpdateAsync(set => set.SetProperty(item => item.TenantId, target.OrganizationId), cancellationToken);
                await dbContext.ProjectAttachments.Where(item => item.ProjectId == id)
                    .ExecuteUpdateAsync(set => set.SetProperty(item => item.TenantId, target.OrganizationId), cancellationToken);
            }
            return revision;
        }, cancellationToken);

    public async Task<IReadOnlyList<ModelVersionSummary>> GetVersionsAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var operation = await dbContext.EnterOperationAsync(cancellationToken);
        if (await GetProjectCoreAsync(id, cancellationToken) is null) throw new InvalidOperationException("The model is unavailable.");
        return await dbContext.ProjectVersions.AsNoTracking().Where(version => version.FlowProjectId == id).OrderByDescending(version => version.VersionNumber)
            .Select(version => new ModelVersionSummary(version.Id, version.VersionNumber, version.Label == "" ? version.Name : version.Label,
                version.CreatedBy, version.CreatedUtc, version.PlannedReleaseUtc, version.ReleasedUtc, version.ReleasedBy)).ToListAsync(cancellationToken);
    }

    public Task<Guid> CreateVersionAsync(Guid id, string label, DateTimeOffset? plannedReleaseUtc = null, CancellationToken cancellationToken = default) =>
        dbContext.InWorkspaceTransactionAsync(async () =>
        {
            var model = await EditableModelAsync(id, cancellationToken, manage: plannedReleaseUtc.HasValue);
            var version = await AddSnapshotAsync(model, WorkspaceAccess.Name(label), plannedReleaseUtc, cancellationToken);
            await SaveModelAsync(cancellationToken);
            return version.Id;
        }, cancellationToken);

    public Task ReleaseVersionAsync(Guid id, Guid versionId, CancellationToken cancellationToken = default) =>
        dbContext.InWorkspaceTransactionAsync(async () =>
        {
            await EditableModelAsync(id, cancellationToken, manage: true);
            var version = await dbContext.ProjectVersions.SingleOrDefaultAsync(version => version.FlowProjectId == id && version.Id == versionId, cancellationToken)
                ?? throw new InvalidOperationException("This version is unavailable.");
            if (version.ReleasedUtc.HasValue) return version.Id;
            version.ReleasedUtc = DateTimeOffset.UtcNow;
            version.ReleasedBy = await ActorNameAsync(cancellationToken);
            await SaveModelAsync(cancellationToken);
            return version.Id;
        }, cancellationToken);

    public async Task<long> RestoreVersionAsync(Guid id, Guid versionId, long expectedRevision, CancellationToken cancellationToken = default)
    {
        using var operation = await dbContext.EnterOperationAsync(cancellationToken);
        var model = await EditableModelAsync(id, cancellationToken, manage: true);
        CheckRevision(model, expectedRevision);
        var version = await dbContext.ProjectVersions.AsNoTracking().SingleOrDefaultAsync(version => version.FlowProjectId == id && version.Id == versionId, cancellationToken)
            ?? throw new InvalidOperationException("This version is unavailable.");
        if (model.WorkspaceProjectId.HasValue && await NameExistsAsync(model.TenantId, model.WorkspaceProjectId, model.FolderPath, version.Name, model.Id, cancellationToken))
            throw new InvalidOperationException("The version's model name is already in use in this folder. Rename the other model before restoring.");
        model.UpdateProject(version.Name, version.BpmnXml, version.LogicXml);
        model.Revision++;
        model.LastEditedBy = await ActorNameAsync(cancellationToken);
        await AddSnapshotAsync(model, $"Restored version {version.VersionNumber}", null, cancellationToken);
        await SaveModelAsync(cancellationToken);
        return model.Revision;
    }

    public Task<IReadOnlyList<ModelPresence>> HeartbeatAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.InWorkspaceTransactionAsync<IReadOnlyList<ModelPresence>>(async () =>
        {
            var model = await GetProjectCoreAsync(id, cancellationToken) ?? throw new InvalidOperationException("The model is unavailable.");
            var user = await access.UserAsync(cancellationToken);
            if (model.CanEdit)
            {
                var presence = await dbContext.ModelEditingPresences.SingleOrDefaultAsync(item => item.ModelId == id && item.UserId == user.Id, cancellationToken);
                if (presence is null)
                {
                    presence = new ModelEditingPresence { ModelId = id, UserId = user.Id };
                    dbContext.ModelEditingPresences.Add(presence);
                }
                presence.LastSeenUtc = DateTimeOffset.UtcNow;
                await dbContext.SaveChangesAsync(cancellationToken);
            }
            var active = await (from presence in dbContext.ModelEditingPresences.AsNoTracking()
                                join editor in dbContext.Users on presence.UserId equals editor.Id
                                where presence.ModelId == id && presence.UserId != user.Id
                                    && (model.WorkspaceId == null || dbContext.WorkspaceMembers.Any(member =>
                                        member.WorkspaceId == model.WorkspaceId && member.UserId == presence.UserId))
                                select new ModelPresence(editor.Id, editor.Email ?? editor.UserName ?? "", presence.LastSeenUtc)).ToListAsync(cancellationToken);
            var threshold = DateTimeOffset.UtcNow.AddSeconds(-75);
            return active.Where(item => item.LastSeenUtc >= threshold).ToList();
        }, cancellationToken);

    public async Task LeaveModelAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var operation = await dbContext.EnterOperationAsync(cancellationToken);
        var user = await access.UserAsync(cancellationToken);
        var presence = await dbContext.ModelEditingPresences.SingleOrDefaultAsync(item => item.ModelId == id && item.UserId == user.Id, cancellationToken);
        if (presence is null) return;
        dbContext.ModelEditingPresences.Remove(presence);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task<FlowProject> EditableModelAsync(Guid id, CancellationToken cancellationToken, bool manage = false, bool includeAttachments = false)
    {
        EnsureTenant();
        var tracked = dbContext.ChangeTracker.Entries<FlowProject>().SingleOrDefault(entry => entry.Entity.Id == id);
        if (tracked is not null) tracked.State = EntityState.Detached;
        IQueryable<FlowProject> query = dbContext.Projects;
        if (includeAttachments) query = query.Include(model => model.Attachments).AsSingleQuery();
        var model = await query.SingleOrDefaultAsync(model => model.Id == id, cancellationToken)
            ?? throw new InvalidOperationException("The requested project does not exist or access has been removed.");
        var (_, role) = await ModelRoleAsync(model, cancellationToken);
        if (manage) WorkspaceAccess.RequireManage(role); else WorkspaceAccess.RequireEdit(role);
        dbContext.AuthorizeModelWrite(model.Id);
        return model;
    }

    private async Task<(Guid? WorkspaceId, string Role)> ModelRoleAsync(FlowProject model, CancellationToken cancellationToken)
    {
        if (model.WorkspaceProjectId is not { } projectId) return (null, "Owner");
        var workspaceId = await dbContext.WorkspaceProjects.Where(project => project.Id == projectId).Select(project => project.WorkspaceId).SingleAsync(cancellationToken);
        return (workspaceId, await access.RoleAsync(workspaceId, cancellationToken));
    }

    private async Task<ProjectVersion> AddSnapshotAsync(FlowProject model, string label, DateTimeOffset? planned, CancellationToken cancellationToken)
    {
        var last = await dbContext.ProjectVersions.Where(version => version.FlowProjectId == model.Id).MaxAsync(version => (int?)version.VersionNumber, cancellationToken) ?? 0;
        var version = new ProjectVersion(model.TenantId, model.Id, last + 1, model.Name, model.BpmnXml, model.LogicXml)
        {
            Label = label, CreatedBy = await ActorNameAsync(cancellationToken), PlannedReleaseUtc = planned
        };
        dbContext.ProjectVersions.Add(version);
        return version;
    }

    private async Task SaveModelAsync(CancellationToken cancellationToken)
    {
        try { await dbContext.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException)
        {
            dbContext.ChangeTracker.Clear();
            throw new InvalidOperationException("Another member saved this model first. Reload it before applying your changes; your changes were not overwritten.");
        }
        catch
        {
            dbContext.ChangeTracker.Clear();
            throw;
        }
    }

    private static void CheckRevision(FlowProject model, long? expected)
    {
        if (model.WorkspaceProjectId.HasValue && expected is null) throw new InvalidOperationException("Reload this model before saving: a revision is required.");
        if (expected.HasValue && model.Revision != expected) throw new InvalidOperationException("Another member saved this model first. Reload it before applying your changes.");
    }

    private async Task<string?> ActorNameAsync(CancellationToken cancellationToken) => tenantContext.UserId is null ? null
        : await dbContext.Users.AsNoTracking().Where(user => user.Id == tenantContext.UserId).Select(user => user.Email ?? user.UserName).SingleOrDefaultAsync(cancellationToken);

    private async Task<Guid> EnsureDefaultContainerAsync(CancellationToken cancellationToken)
    {
        var user = await access.UserAsync(cancellationToken);
        var workspace = await dbContext.Workspaces.Where(item => item.OrganizationId == user.TenantId && item.OwnerUserId == user.Id)
            .OrderBy(item => item.Name).FirstOrDefaultAsync(cancellationToken);
        if (workspace is null)
        {
            workspace = new Workspace { OrganizationId = user.TenantId, OwnerUserId = user.Id, Name = "My workspace" };
            dbContext.Workspaces.Add(workspace);
            dbContext.WorkspaceMembers.Add(new() { WorkspaceId = workspace.Id, UserId = user.Id, Role = "Owner" });
        }
        var container = await dbContext.WorkspaceProjects.Where(item => item.WorkspaceId == workspace.Id).OrderBy(item => item.Name).FirstOrDefaultAsync(cancellationToken);
        if (container is null)
        {
            container = new WorkspaceProject { WorkspaceId = workspace.Id, Name = "Models" };
            dbContext.WorkspaceProjects.Add(container);
        }
        await dbContext.SaveChangesAsync(cancellationToken);
        return container.Id;
    }

    private async Task<string> ValidateNameAsync(FlowProject model, string requestedName, string folder, CancellationToken cancellationToken)
    {
        var name = WorkspaceAccess.Name(requestedName);
        if (model.WorkspaceProjectId.HasValue && await NameExistsAsync(model.TenantId, model.WorkspaceProjectId, folder, name, model.Id, cancellationToken))
            throw new InvalidOperationException("A model with this name already exists in the selected folder.");
        return name;
    }

    private async Task<string> AvailableNameAsync(string name, Guid ownerTenantId, Guid? projectId, string folder, CancellationToken cancellationToken, Guid? exceptId = null)
    {
        var baseName = WorkspaceAccess.Name(name);
        var candidate = baseName;
        var suffix = 1;
        while (await NameExistsAsync(ownerTenantId, projectId, folder, candidate, exceptId, cancellationToken))
        {
            var ending = $" ({suffix++})";
            candidate = baseName[..Math.Min(baseName.Length, 240 - ending.Length)] + ending;
        }
        return candidate;
    }

    private Task<bool> NameExistsAsync(Guid tenantId, Guid? projectId, string folder, string name, Guid? exceptId, CancellationToken cancellationToken) =>
        dbContext.Projects.IgnoreQueryFilters().AnyAsync(model => model.Id != exceptId && model.Name == name
            && (projectId.HasValue ? model.WorkspaceProjectId == projectId && model.FolderPath == folder
                : model.WorkspaceProjectId == null && model.TenantId == tenantId), cancellationToken);

    private void EnsureTenant()
    {
        if (!tenantContext.IsAvailable) throw new InvalidOperationException("A tenant is required for simpleXflow project data.");
    }
}

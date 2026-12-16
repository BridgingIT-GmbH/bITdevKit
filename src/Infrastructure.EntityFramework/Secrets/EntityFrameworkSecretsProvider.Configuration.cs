// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Reads eligible current text versions for configuration publication.</summary>
/// <example><code>ef.WithConfigurationProvider();</code></example>
public sealed partial class EntityFrameworkSecretsProvider<TDbContext>
{
    internal Task<Result<IReadOnlyList<StoredSecret>>> ReadConfigurationPageAsync(
        string prefix, string path, string after, DateTimeOffset now, int size, CancellationToken cancellationToken) =>
        this.InScopeAsync<IReadOnlyList<StoredSecret>>(async db =>
        {
            var names = FilterNames(db, prefix, after)
                .Where(x => x.Enabled && !x.IsBinary && x.DeletedAtUtc == null && (x.ExpiresAtUtc == null || x.ExpiresAtUtc > now));
            if (path is not null)
            {
                names = names.Where(x => x.ConfigurationPath == path);
            }

            var query = from name in names
                        join version in db.SecretVersions.AsNoTracking()
                            on new { name.SecretId, VersionNumber = name.CurrentVersion } equals new { version.SecretId, version.VersionNumber }
                        where !version.IsBinary && (version.ExpiresAtUtc == null || version.ExpiresAtUtc > now)
                        orderby name.NormalizedName
                        select new VersionRow { Name = name, Version = version };
            var rows = await query.Take(size).ToListAsync(cancellationToken).ConfigureAwait(false);
            return Result<IReadOnlyList<StoredSecret>>.Success(rows.Select(ToStored).ToArray());
        }, cancellationToken);
}

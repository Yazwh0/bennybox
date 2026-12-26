using BitMagic.BennyBox.Core.Models;

namespace BitMagic.BennyBox.Core.Services;

public class EpgImportService
{
    private readonly IEnumerable<IEpgSource> _sources;
    private readonly IEpgRepository _epgRepository;
    private readonly IProfileRepository _profileRepository;
    private readonly IChannelRepository? _channelRepository;

    public EpgImportService(IEnumerable<IEpgSource> sources, IEpgRepository epgRepository, IProfileRepository profileRepository,
        IChannelRepository? channelRepository = null)
    {
        _sources = sources;
        _epgRepository = epgRepository;
        _profileRepository = profileRepository;
        _channelRepository = channelRepository;
    }

    public async Task ImportAsync(ProfileSource profile, CancellationToken cancellationToken = default)
    {
        if (profile.EpgSourceType == EpgSourceType.None)
        {
            return;
        }

        var source = _sources.FirstOrDefault(s => s.SourceType == profile.EpgSourceType)
            ?? throw new InvalidOperationException($"No EPG source registered for '{profile.EpgSourceType}'.");

        var fetchResult = await source.GetProgrammesAsync(profile, cancellationToken);

        // A 304 means the EPG feed hasn't changed since we last imported it - skip the (potentially
        // 100k+ row) delete+reinsert entirely.
        if (!fetchResult.NotModified)
        {
            var programmes = fetchResult.Programmes!;
            if (_channelRepository is not null)
            {
                programmes = MatchChannelIdCase(programmes, await _channelRepository.GetChannelsAsync(profile.Id, cancellationToken));
            }

            await _epgRepository.ReplaceProgrammesAsync(profile.Id, programmes, cancellationToken);
        }

        var changed = false;
        if (fetchResult.ETag is not null)
        {
            profile.EpgETag = fetchResult.ETag;
            changed = true;
        }
        if (fetchResult.LastModified is not null)
        {
            profile.EpgLastModified = fetchResult.LastModified;
            changed = true;
        }
        if (changed)
        {
            await _profileRepository.UpdateAsync(profile, cancellationToken);
        }
    }

    // Feeds don't always spell a channel's id with the same case as the playlist does ("BBCOne.uk" vs
    // "bbcone.uk"). Storing each programme under the channel's own spelling lets lookups by channel
    // id match exactly, so they can use the (ChannelTvgId, StartUtc) index - see
    // IEpgRepository.GetProgrammesForChannelsInRangeAsync.
    private static async IAsyncEnumerable<EpgProgramme> MatchChannelIdCase(IAsyncEnumerable<EpgProgramme> programmes, IReadOnlyList<Channel> channels)
    {
        var spelling = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var channel in channels)
        {
            if (!string.IsNullOrEmpty(channel.TvgId))
            {
                spelling.TryAdd(channel.TvgId, channel.TvgId);
            }
        }

        await foreach (var programme in programmes)
        {
            if (spelling.TryGetValue(programme.ChannelTvgId, out var channelId) && !string.Equals(channelId, programme.ChannelTvgId, StringComparison.Ordinal))
            {
                programme.ChannelTvgId = channelId;
            }

            yield return programme;
        }
    }
}
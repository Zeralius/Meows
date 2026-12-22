using Meows.Plugins.Abstractions;
using Meows.Plugins.Prowl.Services;

namespace Meows.Plugins.Prowl.ViewModels;

/// <summary>One thing to watch, as it is kept.</summary>
public sealed class Target
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

    public string Name { get; set; } = "";

    public string Address { get; set; } = "";

    public bool OwnCertificate { get; set; }
}

/// <summary>One line of the list: what is watched and what the last check found.</summary>
public sealed class TargetViewModel(Target target, Action changed) : ObservableObject
{
    /// <summary>How long before a certificate runs out it is worth saying so. Renewal usually happens at thirty days.</summary>
    public const int CertificateDays = 14;

    private Finding? _last;
    private DateTime? _since;

    public Target Target { get; } = target;

    public string Name => Target.Name.Length > 0 ? Target.Name : Target.Address;

    public string Address => Target.Address;

    public bool IsWeb => Services.Address.Parse(Target.Address)?.Url?.Scheme == "https";

    public bool OwnCertificate
    {
        get => Target.OwnCertificate;
        set
        {
            if (Target.OwnCertificate == value)
                return;
            Target.OwnCertificate = value;
            OnPropertyChanged();
            changed();
        }
    }

    public Finding? Last => _last;

    public DateTime? Since => _since;

    public bool IsDown => _last is { IsUp: false };

    public bool IsUp => _last is { IsUp: true };

    public int? CertificateLeft => _last?.CertificateUntil is { } until ? (int)Math.Floor((until - DateTime.Now).TotalDays) : null;

    public bool CertificateEndsSoon => IsUp && CertificateLeft is <= CertificateDays;

    public string Glyph => _last is null ? "·" : IsDown ? "✕" : CertificateEndsSoon ? "!" : "✓";

    public string StateText => _last switch
    {
        null => MeowsText.Current["prowl.state.unknown"],
        { IsUp: true } => MeowsText.Current.Format("prowl.state.up", _last.Milliseconds),
        _ => MeowsText.Current.Format("prowl.state.down", _since?.ToString("g") ?? ""),
    };

    /// <summary>What is wrong, or how long the certificate holds.</summary>
    public string DetailText
    {
        get
        {
            if (_last is null)
                return "";
            if (_last.Trouble != Trouble.None)
                return MeowsText.Current.Format("prowl.trouble." + _last.Trouble.ToString().ToLowerInvariant(), _last.Detail);
            return CertificateLeft is { } days ? MeowsText.Current.Format("prowl.certificate", days) : "";
        }
    }

    /// <summary>Takes what a check found. True when it went from answering to not, or back; the first look is neither.</summary>
    internal bool Take(Finding found, DateTime now)
    {
        var turned = _last is not null && _last.IsUp != found.IsUp;
        if (_last is null || turned)
            _since = now;
        _last = found;
        OnEverythingChanged();
        return turned;
    }

    internal void Reread() => OnEverythingChanged();
}

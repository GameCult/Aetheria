using System;
using System.Collections.Generic;
using Aetheria.Aetherlight;
using Aetheria.Aetherlight.Weaver;

public sealed class AetheriaNarrativeBinding
{
    private readonly SubjectId _subject;
    private readonly AetherlightRunHost _host;

    public AetheriaNarrativeBinding(SubjectId subject, AetherlightRunHost host)
    {
        if (subject.IsEmpty)
        {
            throw new ArgumentException("SubjectId cannot be empty.", nameof(subject));
        }

        _subject = subject;
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public SubjectId Subject => _subject;

    public ulong HeadRevision => _host.HeadRevision;

    public IReadOnlyList<WovenBeat> QueryBeats(DeliverySurface surface, WeaverContext context = null) =>
        _host.WeaveFor(_subject, surface, context);

    public IReadOnlyList<WovenContractOffer> QueryContracts(WeaverContext context = null) =>
        _host.QueryContracts(_subject, context);

    public SubmitReceipt ExecuteAction(
        ProposedWeaverAction action,
        ulong expectedRevision,
        byte[] orderPayload = null)
    {
        if (action == null)
        {
            throw new ArgumentNullException(nameof(action));
        }

        if (action.Observer != _subject)
        {
            throw new ArgumentException("Action observer must match the bound SubjectId.", nameof(action));
        }

        if (!_host.IsActionCurrentlyOffered(_subject, action))
        {
            throw new InvalidOperationException("Action is not currently offered to the bound subject.");
        }

        return _host.ExecuteAction(_subject, action, expectedRevision, orderPayload);
    }
}

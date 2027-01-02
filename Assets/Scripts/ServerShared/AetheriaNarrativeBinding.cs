using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Aetheria.Aetherlight;
using Aetheria.Aetherlight.Weaver;

public sealed class AetheriaNarrativeBinding
{
    private readonly SubjectId _subject;
    private readonly AetherlightRunHost _host;
    private readonly ConditionalWeakTable<ProposedWeaverAction, WeaverContext> _actionContexts =
        new ConditionalWeakTable<ProposedWeaverAction, WeaverContext>();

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

    public IReadOnlyList<WovenBeat> QueryBeats(DeliverySurface surface, WeaverContext context = null)
    {
        IReadOnlyList<WovenBeat> beats = _host.WeaveFor(_subject, surface, context);
        if (context != null)
        {
            for (int i = 0; i < beats.Count; i++)
            {
                WovenBeat beat = beats[i];
                for (int j = 0; j < beat.ProposedActions.Count; j++)
                {
                    RememberActionContext(beat.ProposedActions[j], context);
                }

                if (beat.ContractOffer?.Action != null)
                {
                    RememberActionContext(beat.ContractOffer.Action, context);
                }
            }
        }

        return beats;
    }

    public IReadOnlyList<WovenContractOffer> QueryContracts(WeaverContext context = null)
    {
        IReadOnlyList<WovenContractOffer> offers = _host.QueryContracts(_subject, context);
        if (context != null)
        {
            for (int i = 0; i < offers.Count; i++)
            {
                if (offers[i].Action != null)
                {
                    RememberActionContext(offers[i].Action, context);
                }
            }
        }

        return offers;
    }

    public SubmitReceipt ExecuteAction(
        ProposedWeaverAction action,
        ulong expectedRevision,
        byte[] orderPayload = null,
        WeaverContext context = null)
    {
        if (action == null)
        {
            throw new ArgumentNullException(nameof(action));
        }

        if (action.Observer != _subject)
        {
            throw new ArgumentException("Action observer must match the bound SubjectId.", nameof(action));
        }

        WeaverContext effectiveContext = context;
        if (effectiveContext == null)
        {
            _actionContexts.TryGetValue(action, out effectiveContext);
        }

        if (!_host.IsActionCurrentlyOffered(_subject, action, effectiveContext))
        {
            throw new InvalidOperationException("Action is not currently offered to the bound subject.");
        }

        return _host.ExecuteAction(_subject, action, expectedRevision, orderPayload);
    }

    private void RememberActionContext(ProposedWeaverAction action, WeaverContext context)
    {
        if (action == null || context == null)
        {
            return;
        }

        _actionContexts.Remove(action);
        _actionContexts.Add(action, context);
    }
}

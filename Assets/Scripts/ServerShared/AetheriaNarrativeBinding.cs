using System;
using System.Collections.Generic;
using Aetheria.Aetherlight;
using Aetheria.Aetherlight.Weaver;

public sealed class AetheriaNarrativeBinding
{
    private static readonly DeliverySurface[] AllSurfaces =
    {
        DeliverySurface.ContractBoard,
        DeliverySurface.ZoneRadio,
        DeliverySurface.DockDialogue,
        DeliverySurface.InterceptHail,
    };

    private static readonly WeaverContext OfferCheckContext = new WeaverContext(maxBeats: int.MaxValue);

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

        if (!IsCurrentlyOffered(action))
        {
            throw new InvalidOperationException("Action is not currently offered to the bound subject.");
        }

        return _host.ExecuteAction(_subject, action, expectedRevision, orderPayload);
    }

    private bool IsCurrentlyOffered(ProposedWeaverAction requested)
    {
        for (int s = 0; s < AllSurfaces.Length; s++)
        {
            IReadOnlyList<WovenBeat> beats = _host.WeaveFor(_subject, AllSurfaces[s], OfferCheckContext);
            for (int b = 0; b < beats.Count; b++)
            {
                IReadOnlyList<ProposedWeaverAction> actions = beats[b].ProposedActions;
                for (int a = 0; a < actions.Count; a++)
                {
                    if (ActionMatches(actions[a], requested))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool ActionMatches(ProposedWeaverAction offered, ProposedWeaverAction requested)
    {
        if (ReferenceEquals(offered, requested))
        {
            return true;
        }

        if (offered == null || requested == null)
        {
            return false;
        }

        return offered.Observer == requested.Observer
            && string.Equals(offered.ActionId, requested.ActionId, StringComparison.Ordinal)
            && string.Equals(offered.Label, requested.Label, StringComparison.Ordinal)
            && offered.AffordanceId == requested.AffordanceId
            && offered.AffordanceKind == requested.AffordanceKind
            && offered.RequiresOrderPayload == requested.RequiresOrderPayload
            && Nullable.Equals(offered.Commitment, requested.Commitment)
            && Nullable.Equals(offered.Speech, requested.Speech)
            && Nullable.Equals(offered.RenderPath, requested.RenderPath)
            && BindingsEqual(offered.Bindings, requested.Bindings)
            && EffectsEqual(offered.ProposedEffects, requested.ProposedEffects);
    }

    private static bool BindingsEqual(IReadOnlyList<RoleBinding> left, IReadOnlyList<RoleBinding> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (int i = 0; i < left.Count; i++)
        {
            if (left[i].Role != right[i].Role || !TargetsEqual(left[i].Target, right[i].Target))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TargetsEqual(Target left, Target right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is Target.SubjectTarget ls && right is Target.SubjectTarget rs)
        {
            return ls.Id == rs.Id;
        }

        if (left is Target.EntityTarget le && right is Target.EntityTarget re)
        {
            return le.Id == re.Id;
        }

        if (left is Target.EdgeTarget led && right is Target.EdgeTarget red)
        {
            return led.Id == red.Id;
        }

        return false;
    }

    private static bool EffectsEqual(IReadOnlyList<ProposedEffect> left, IReadOnlyList<ProposedEffect> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (int i = 0; i < left.Count; i++)
        {
            if (left[i].Slot != right[i].Slot || !MagnitudesEqual(left[i].Magnitude, right[i].Magnitude))
            {
                return false;
            }
        }

        return true;
    }

    private static bool MagnitudesEqual(Magnitude left, Magnitude right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is Magnitude.NoneMagnitude && right is Magnitude.NoneMagnitude)
        {
            return true;
        }

        if (left is Magnitude.QuantityMagnitude lq && right is Magnitude.QuantityMagnitude rq)
        {
            return lq.Value == rq.Value;
        }

        if (left is Magnitude.CostMagnitude lc && right is Magnitude.CostMagnitude rc)
        {
            return lc.Value == rc.Value;
        }

        return false;
    }
}

/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using CultMath;
using static CultMath.math;

// Why a give ended. Notification only: nothing reads it to decide anything.
public enum GiveEnd
{
    Done,
    Stopped,
    OutOfRange,
    ReceiverGone,
    ReceiverFull,
    NothingLeft,
    GiverDocked,
    GiverGone
}

// A pilot's standing offer of goods to a ship alongside. Runtime only: nothing about a give is saved.
public sealed class GiveOrder
{
    public readonly Entity Receiver;
    // A stack order is for any stack the item StacksWith in the giver's bays (the same design, and for a compound
    // commodity the same lot); a unit order is for this instance.
    public readonly ItemInstance Item;
    // Units still to move.
    public int Remaining { get; internal set; }
    // Units earned and not yet moved, fractional between steps.
    internal double Budget;

    internal GiveOrder(Entity receiver, ItemInstance item, int quantity)
    {
        Receiver = receiver;
        Item = item;
        Remaining = quantity;
    }
}

// The one owner of a give's progress and its end (ruling tender-transfer-verb). A ship's own pilot asks for a give through
// PilotCommand.Give and PilotApplier starts it here; nothing else moves goods out of a hold in space (ruling
// transfer-is-give-only). Every unit moves through EquippedCargoBay.TryTransferItem, the one conserving bay-to-bay commit.
public static class CargoTransfer
{
    [ThreadStatic] private static List<Entity> _giversScratch;

    internal static void Begin(Entity giver, GiveOrder order)
    {
        End(giver, GiveEnd.Stopped);
        giver.Giving = order;
    }

    // Ends the giver's give, if it has one, for the reason.
    internal static void End(Entity giver, GiveEnd reason, int moved = 0)
    {
        var order = giver.Giving;
        if (order == null) return;
        giver.Giving = null;
        giver.LastGiveEnd = reason;
        giver.Zone?.CargoTransferred.OnNext((giver, order.Receiver, giver.ItemManager.GetData(order.Item), moved, reason));
    }

    // One step of every give in the zone: the receiver is still here and alongside, and the rate earns units, each moved
    // into the first receiver bay that takes it.
    public static void Step(Zone zone, float deltaTime)
    {
        var zoneEntities = zone.Entities;
        var entityCount = zoneEntities.Count;
        var givers = _giversScratch;
        _giversScratch = null;
        if (givers == null) givers = new List<Entity>();
        givers.Clear();
        try
        {
            for (var i = 0; i < entityCount; i++)
            {
                var entity = zoneEntities[i];
                if (entity.Giving != null) givers.Add(entity);
            }
            if (givers.Count == 0) return;

            for (var i = 0; i < givers.Count; i++)
            {
                var giver = givers[i];
                var order = giver.Giving;
                if (order == null) continue;
                var settings = giver.ItemManager.GameplaySettings;
                var range = settings.DockingDistance;
                if (!zoneEntities.Contains(order.Receiver))
                {
                    End(giver, GiveEnd.ReceiverGone);
                    continue;
                }
                if (lengthsq(order.Receiver.Position.xz - giver.Position.xz) > range * range)
                {
                    End(giver, GiveEnd.OutOfRange);
                    continue;
                }

                order.Budget += (double) settings.TransferRate * deltaTime;
                var moved = 0;
                while (order.Budget >= 1 && order.Remaining > 0)
                {
                    var source = Source(giver, order);
                    if (source.Bay == null)
                    {
                        End(giver, GiveEnd.NothingLeft, moved);
                        break;
                    }
                    if (!Move(source.Bay, source.Item, order.Receiver))
                    {
                        End(giver, GiveEnd.ReceiverFull, moved);
                        break;
                    }
                    order.Budget -= 1;
                    order.Remaining--;
                    moved++;
                }
                if (giver.Giving == order)
                {
                    if (order.Remaining == 0) End(giver, GiveEnd.Done, moved);
                    else if (moved > 0) zone.CargoTransferred.OnNext((giver, order.Receiver, giver.ItemManager.GetData(order.Item), moved, null));
                }
            }
        }
        finally
        {
            givers.Clear();
            _giversScratch = givers;
        }
    }

    // Where the next unit comes from: the first stack in the giver's bays the order's item StacksWith, or the unit itself.
    private static (EquippedCargoBay Bay, ItemInstance Item) Source(Entity giver, GiveOrder order)
    {
        var bays = giver.CargoBays;
        var bayCount = bays.Count;
        var wanted = order.Item as ICommodityStack;
        for (var i = 0; i < bayCount; i++)
        {
            var bay = bays[i];
            if (wanted != null)
            {
                if (bay.ItemsOfType.TryGetValue(order.Item.Data.Key, out var stacks))
                {
                    for (var j = 0; j < stacks.Count; j++)
                    {
                        var stack = stacks[j];
                        if (wanted.StacksWith(stack)) return (bay, stack);
                    }
                }
            }
            else if (bay.Cargo.ContainsKey(order.Item)) return (bay, order.Item);
        }
        return (null, null);
    }

    // One unit of a stack, or the unit itself, into the first receiver bay that takes it.
    private static bool Move(EquippedCargoBay from, ItemInstance item, Entity receiver)
    {
        var bays = receiver.CargoBays;
        for (var i = 0; i < bays.Count; i++)
            if (from.TryTransferItem(bays[i], item, 1)) return true;
        return false;
    }
}

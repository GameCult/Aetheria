/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UniRx;
using UniRx.Triggers;
using CultMath;
using UnityEngine.InputSystem;
using UnityEngine.UI;

public class InventoryMenu : MonoBehaviour
{
    public InventoryPanel[] InventoryPanels;
    public PropertiesPanel PropertiesPanel;
    public ActionGameManager GameManager;
    public RectTransform DragParent;
    public ConfirmationDialog Dialog;
    // public ClickCatcher Background;

    private int _currentPanel = -1;
    
    private InventoryPanel _selectedPanel;
    private ItemInstance _selectedItem;
    private void OnEnable()
    {
        // Background.gameObject.SetActive(true);

        // Background.OnEnter.Subscribe(enter =>
        // {
        //     _destroyItem = true;
        // });
        // BackgroundExited.OnPointerExitAsObservable().Subscribe(enter =>
        // {
        //     _destroyItem = false;
        // });
        var cargo = GameManager.DockingBay ?? GameManager.CurrentEntity.CargoBays.FirstOrDefault();
        if (cargo!=null)
            InventoryPanels[0].Display(cargo);
        else InventoryPanels[0].Clear();
        if(GameManager.CurrentEntity != null)
            InventoryPanels[1].Display(GameManager.CurrentEntity);
        else InventoryPanels[1].Clear();
    }

    private void OnDisable()
    {
        // Background.gameObject.SetActive(false);
    }

    void Start()
    {
        UiSfxBinder.BindTree(this);
        PropertiesPanel.GameManager = GameManager;
        foreach (var panel in InventoryPanels)
        {
            panel.OnClickAsObservable().Subscribe(e =>
            {
                if (e.data is InventoryCargoEventData cargoEvent)
                {
                    var item = cargoEvent.CargoBay.Occupancy[cargoEvent.Position.x, cargoEvent.Position.y];
                    if(item!=null)
                    {
                        if (e.clickCount == 2)
                        {
                            var otherPanel = panel == InventoryPanels[0] ? InventoryPanels[1] : InventoryPanels[0];
                            if (otherPanel.CanDropItem(item))
                            {
                                otherPanel.DropItem(item);
                                SfxHooks.EmitUi(SfxCue.InventoryEquip);
                                cargoEvent.CargoBay.Remove(item);
                                panel.RefreshCells();
                                otherPanel.RefreshCells();
                            }
                            else
                            {
                                SfxHooks.EmitUi(SfxCue.InventoryInvalidDrop);
                            }
                        }
                        else
                        {
                            _selectedPanel?.SetHighlight(_selectedItem, false);
                            PropertiesPanel.Inspect(item);
                            _selectedPanel = panel;
                            _selectedItem = item;
                            panel.SetHighlight(item, true);
                            SfxHooks.EmitUi(SfxCue.UiClick);
                        }
                    }
                }
                else if (e.data is InventoryEntityEventData entityEvent)
                {
                    var part = entityEvent.Entity.Parts != null && entityEvent.PartIndex >= 0 && entityEvent.PartIndex < entityEvent.Entity.Parts.Length
                        ? entityEvent.Entity.Parts[entityEvent.PartIndex] : null;
                    var item = part != null
                        ? part.GearOccupancy[entityEvent.Position.x, entityEvent.Position.y]
                        : entityEvent.Entity.GearOccupancy[entityEvent.Position.x, entityEvent.Position.y];
                    if (item != null)
                    {
                        if (e.clickCount == 2)
                        {
                            var otherPanel = panel == InventoryPanels[0] ? InventoryPanels[1] : InventoryPanels[0];
                            if (otherPanel.CanDropItem(item.EquippableItem))
                            {
                                if (!entityEvent.Entity.Active)
                                {
                                    if (entityEvent.Entity.TryUnequip(item) != null)
                                    {
                                        otherPanel.DropItem(item.EquippableItem);
                                        SfxHooks.EmitUi(SfxCue.InventoryUnequip);
                                        panel.RefreshCells();
                                        otherPanel.RefreshCells();
                                    }
                                    else
                                    {
                                        SfxHooks.EmitUi(SfxCue.InventoryInvalidDrop);
                                    }
                                }
                                else
                                {
                                    SfxHooks.EmitUi(SfxCue.InventoryInvalidDrop);
                                }
                            }
                            else
                            {
                                SfxHooks.EmitUi(SfxCue.InventoryInvalidDrop);
                            }
                        }
                        else
                        {
                            _selectedPanel?.SetHighlight(_selectedItem, false);
                            PropertiesPanel.Inspect(item);
                            _selectedPanel = panel;
                            _selectedItem = item.EquippableItem;
                            panel.SetHighlight(_selectedItem, true);
                            SfxHooks.EmitUi(SfxCue.UiClick);
                        }
                    }
                }
            });

            panel.OnBackgroundClick.Subscribe(data =>
            {
                if (GameManager.CurrentEntity == null) return; // Only show ship settings if there's a ship, duh!
                
                PropertiesPanel.Clear();
                PropertiesPanel.AddField("Shutdown Threshold",
                    () => GameManager.CurrentEntity.Settings.ShutdownPerformance,
                    f => GameManager.CurrentEntity.Settings.ShutdownPerformance = f,
                    0,
                    1);
            });
        }
    }

    void Update()
    {
        // if (Keyboard.current.qKey.wasPressedThisFrame && _dragItem != null)
        // {
        //     _dragItem.Rotation = (ItemRotation) (((int) _dragItem.Rotation + 1) % 4);
        // }
        // if (Keyboard.current.eKey.wasPressedThisFrame && _dragItem != null)
        // {
        //     _dragItem.Rotation = (ItemRotation) (((int) _dragItem.Rotation + 3) % 4);
        // }
    }
}

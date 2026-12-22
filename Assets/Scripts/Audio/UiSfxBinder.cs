/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

// Idempotent UI control SFX component safe under Prototype pooling.
// Attaching or reconfiguring updates cues without registering duplicate UnityEvent listeners.
public sealed class UiControlSfx : MonoBehaviour, IPointerEnterHandler
{
    private const float SliderTickMinInterval = 0.04f;

    public bool EmitHover = true;
    public SfxCue HoverCue = SfxCue.UiHover;
    public bool EmitClick = true;
    public SfxCue ClickCue = SfxCue.UiClick;
    public bool EmitToggle = true;
    public SfxCue SliderCue = SfxCue.UiSliderTick;

    private bool _listenersBound;
    private float _lastSliderTickTime = -1f;
    private Selectable _selectable;

    public void Configure(
        SfxCue? clickCue = null,
        SfxCue? hoverCue = SfxCue.UiHover,
        bool bindButtonClick = true,
        bool bindToggle = true,
        SfxCue sliderCue = SfxCue.UiSliderTick)
    {
        EmitHover = hoverCue.HasValue;
        if (hoverCue.HasValue) HoverCue = hoverCue.Value;

        EmitClick = bindButtonClick;
        if (clickCue.HasValue) ClickCue = clickCue.Value;

        EmitToggle = bindToggle;
        SliderCue = sliderCue;

        BindListenersOnce();
    }

    private void Awake()
    {
        BindListenersOnce();
    }

    private void BindListenersOnce()
    {
        if (_listenersBound) return;
        _listenersBound = true;
        _selectable = GetComponent<Selectable>();

        var button = GetComponent<Button>();
        if (button != null)
            button.onClick.AddListener(HandleButtonClick);

        var toggle = GetComponent<Toggle>();
        if (toggle != null)
            toggle.onValueChanged.AddListener(HandleToggleChanged);

        var slider = GetComponent<Slider>();
        if (slider != null)
            slider.onValueChanged.AddListener(HandleSliderChanged);
    }

    public void OnPointerEnter(PointerEventData eventData)
    {
        if (!EmitHover) return;
        if (_selectable != null && !_selectable.IsInteractable()) return;
        SfxHooks.EmitUi(HoverCue);
    }

    private void HandleButtonClick()
    {
        if (!EmitClick) return;
        SfxHooks.EmitUi(ClickCue);
    }

    private void HandleToggleChanged(bool isOn)
    {
        if (!EmitToggle) return;
        SfxHooks.EmitUi(isOn ? SfxCue.UiToggleOn : SfxCue.UiToggleOff);
    }

    private void HandleSliderChanged(float _)
    {
        var now = Time.unscaledTime;
        if (now - _lastSliderTickTime < SliderTickMinInterval) return;
        _lastSliderTickTime = now;
        SfxHooks.EmitUi(SliderCue);
    }
}

public static class UiSfxBinder
{
    public static UiControlSfx AttachControl(
        Component target,
        SfxCue? clickCue = null,
        SfxCue? hoverCue = SfxCue.UiHover,
        bool bindButtonClick = true,
        bool bindToggle = true,
        SfxCue sliderCue = SfxCue.UiSliderTick)
    {
        if (target == null) return null;
        return AttachControl(target.gameObject, clickCue, hoverCue, bindButtonClick, bindToggle, sliderCue);
    }

    public static UiControlSfx AttachControl(
        GameObject target,
        SfxCue? clickCue = null,
        SfxCue? hoverCue = SfxCue.UiHover,
        bool bindButtonClick = true,
        bool bindToggle = true,
        SfxCue sliderCue = SfxCue.UiSliderTick)
    {
        if (target == null) return null;
        var control = target.GetComponent<UiControlSfx>();
        if (control == null)
            control = target.AddComponent<UiControlSfx>();
        control.Configure(clickCue, hoverCue, bindButtonClick, bindToggle, sliderCue);
        return control;
    }

    public static void BindTree(Component root)
    {
        if (root == null) return;
        BindTree(root.gameObject);
    }

    public static void BindTree(GameObject root)
    {
        if (root == null) return;

        foreach (var button in root.GetComponentsInChildren<Button>(true))
        {
            if (button.GetComponent<UiControlSfx>() == null)
                AttachControl(button.gameObject, SfxCue.UiClick, SfxCue.UiHover, bindButtonClick: true);
        }

        foreach (var toggle in root.GetComponentsInChildren<Toggle>(true))
        {
            if (toggle.GetComponent<UiControlSfx>() == null)
                AttachControl(toggle.gameObject, clickCue: null, hoverCue: SfxCue.UiHover, bindButtonClick: false, bindToggle: true);
        }

        foreach (var slider in root.GetComponentsInChildren<Slider>(true))
        {
            if (slider.GetComponent<UiControlSfx>() == null)
                AttachControl(slider.gameObject, clickCue: null, hoverCue: SfxCue.UiHover, bindButtonClick: false, bindToggle: false, sliderCue: SfxCue.UiSliderTick);
        }
    }
}

using System.Collections;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// A settings window cloned at runtime from the Alarm window (same frame, header, scroll view and footer as the
/// app's own menus), with its content replaced by rows laid out top to bottom: section titles, choice rows,
/// checkboxes, text boxes, API-key boxes, status lines and dropdowns. Every row reads its value through a
/// refresher, so the window always shows the saved settings. Subclasses list their rows in <see cref="BuildRows"/>.
/// The scene file is not modified.
/// </summary>
public abstract class SusuSettingsWindow : MonoBehaviour
{
    const string WindowTemplate = "AlarmMenuCanvas";
    const string ToggleTemplate = "Discord RPC";

    // Layout (content units). Every row spans RowWidth and is centred in the content.
    protected const float RowWidth = 560f, RowHeight = 54f, RowGap = 12f, SectionHeight = 46f, SectionGap = 10f,
        ToggleHeight = 44f, NoteHeight = 26f, TopPadding = 22f, BottomPadding = 28f;

    protected GameObject window;
    protected TMP_Text titleTemplate;
    protected RectTransform buttonTemplate, toggleTemplate, content;
    protected float y;
    readonly List<System.Action> refreshers = new List<System.Action>();
    bool firstSection = true;

    public bool IsOpen => window != null && window.activeSelf;

    protected abstract string WindowName { get; }
    protected abstract string Title { get; }
    protected abstract string LogTag { get; }
    protected abstract (string label, System.Action onClick) FooterLeft { get; }
    protected virtual (string label, System.Action onClick) FooterRight => ("CLOSE", Close);

    /// <summary>Adds the rows with the helpers below.</summary>
    protected abstract void BuildRows();

    /// <summary>Called once the window exists (e.g. to add a radial slice). Return false to be asked again.</summary>
    protected virtual bool AfterBuild() => true;

    protected virtual void OnEnable() => SusuAiSettings.Changed += Refresh;
    protected virtual void OnDisable() => SusuAiSettings.Changed -= Refresh;

    IEnumerator Start()
    {
        bool built = false, after = false;
        for (int attempt = 0; attempt < 60 && !(built && after); attempt++)
        {
            if (!built) built = BuildWindow();
            if (built && !after) after = AfterBuild();
            if (!(built && after)) yield return new WaitForSecondsRealtime(0.5f);
        }
        if (!built) Debug.LogWarning($"[{LogTag}] Could not build the window (template not found).");
    }

    public void Toggle()
    {
        if (window == null) return;
        if (window.activeSelf) Close();
        else Open();
    }

    public void Open()
    {
        if (window == null) return;
        foreach (var ma in Resources.FindObjectsOfTypeAll<MenuActions>())
        {
            if (!ma.gameObject.scene.IsValid()) continue;
            foreach (var e in ma.menuEntries)
                if (e.menu != null && e.menu != window && e.menu.activeSelf) e.menu.SetActive(false);
        }
        Refresh();
        window.SetActive(true);
    }

    public void Close()
    {
        if (window != null) window.SetActive(false);
    }

    protected void Refresh()
    {
        foreach (var r in refreshers) r();
    }

    // ---------- Window ----------

    bool BuildWindow()
    {
        var template = SusuVoicesMenu.FindSceneObject(WindowTemplate);
        if (template == null) return false;

        // The template canvas is inactive in the scene, so the copy starts inactive too and none of its
        // scripts (localisation, alarm UI) run before they are stripped.
        window = Instantiate(template, template.transform.parent);
        window.name = WindowName;
        window.SetActive(false);

        foreach (var mb in window.GetComponentsInChildren<MonoBehaviour>(true))
            if (mb != null && mb.GetType().Name == "LocalizeStringEvent") DestroyImmediate(mb);

        var outer = window.transform.Find("OuterMenuAlarm");
        var main = window.transform.Find("MainMenuAlarm");
        if (outer == null || main == null) { Debug.LogWarning($"[{LogTag}] Alarm window layout changed."); return true; }
        outer.name = "Outer" + WindowName;
        main.name = "Main" + WindowName;

        titleTemplate = outer.Find("Header/TitleText")?.GetComponent<TMP_Text>();
        if (titleTemplate != null) titleTemplate.text = Title;

        var footer = outer.Find("Footer");
        if (footer != null)
        {
            var left = footer.Find("Add Alarm") as RectTransform;
            var right = footer.Find("Add Timer") as RectTransform;
            buttonTemplate = left != null ? left : right;
            var l = FooterLeft;
            var r = FooterRight;
            FitLabel(SusuVoicesMenu.Rebind(left, l.label, () => l.onClick()), 20f);
            FitLabel(SusuVoicesMenu.Rebind(right, r.label, () => r.onClick()), 20f);
        }

        content = main.Find("Viewport/Content") as RectTransform;
        if (content == null || buttonTemplate == null || titleTemplate == null) { Debug.LogWarning($"[{LogTag}] Alarm window layout changed."); return true; }

        var old = new List<GameObject>();
        foreach (Transform child in content) old.Add(child.gameObject);
        foreach (var go in old) DestroyImmediate(go);
        foreach (var lg in content.GetComponents<LayoutGroup>()) lg.enabled = false;
        var fitter = content.GetComponent<ContentSizeFitter>();
        if (fitter != null) fitter.enabled = false;

        toggleTemplate = SusuVoicesMenu.FindSceneObject(ToggleTemplate)?.transform as RectTransform;
        y = TopPadding;
        BuildRows();
        content.sizeDelta = new Vector2(content.sizeDelta.x, y + BottomPadding);

        foreach (var ma in Resources.FindObjectsOfTypeAll<MenuActions>())
        {
            if (!ma.gameObject.scene.IsValid() || ma.menuEntries.Exists(e => e.menu == window)) continue;
            ma.menuEntries.Add(new MenuEntry { menu = window, blockMovement = true });
        }

        Refresh();
        Debug.Log($"[{LogTag}] {Title} window ready.");
        return true;
    }

    /// <summary>One-line label that shrinks to fit its box instead of spilling out of it.</summary>
    protected static void FitLabel(TMP_Text label, float maxSize, float minSize = 11f)
    {
        if (label == null) return;
        label.enableAutoSizing = true;
        label.fontSizeMax = maxSize;
        label.fontSizeMin = minSize;
        label.characterSpacing = Mathf.Min(label.characterSpacing, 2f);
        label.textWrappingMode = TextWrappingModes.NoWrap;
        label.overflowMode = TextOverflowModes.Ellipsis;
        label.margin = new Vector4(8f, 0f, 8f, 0f);
        var r = label.rectTransform;
        if (r.parent is RectTransform)
        {
            // Fill the button so the label is clipped by its edges, not by the template's narrow text box.
            r.anchorMin = Vector2.zero;
            r.anchorMax = Vector2.one;
            r.pivot = new Vector2(0.5f, 0.5f);
            r.offsetMin = r.offsetMax = Vector2.zero;
        }
    }

    // ---------- Rows ----------

    protected void Section(string text)
    {
        if (!firstSection) y += SectionGap;
        firstSection = false;
        var go = Instantiate(titleTemplate.gameObject, content);
        go.name = "Section " + text;
        var rect = (RectTransform)go.transform;
        rect.localScale = Vector3.one;
        rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 1f);
        rect.pivot = new Vector2(0.5f, 0.5f);
        rect.sizeDelta = new Vector2(RowWidth, SectionHeight - 10f);
        rect.anchoredPosition = new Vector2(0f, -(y + SectionHeight * 0.5f));
        var t = go.GetComponent<TMP_Text>();
        t.text = text;
        t.enableAutoSizing = true;
        t.fontSizeMax = 21f;
        t.fontSizeMin = 12f;
        t.characterSpacing = 2f;
        t.margin = Vector4.zero;
        t.textWrappingMode = TextWrappingModes.NoWrap;
        t.overflowMode = TextOverflowModes.Ellipsis;
        t.alignment = TextAlignmentOptions.MidlineLeft;
        t.raycastTarget = false;
        y += SectionHeight;
    }

    /// <summary>One row of buttons where exactly one is selected (underlined and bright; the others dimmed).</summary>
    protected void Choice(string[] labels, string[] values, System.Func<string> get, System.Action<string> set)
    {
        int n = labels.Length;
        const float gap = 10f;
        float w = (RowWidth - gap * (n - 1)) / n;
        var texts = new TMP_Text[n];
        for (int i = 0; i < n; i++)
        {
            var btn = (RectTransform)Instantiate(buttonTemplate.gameObject, content).transform;
            btn.name = "Option " + labels[i];
            btn.localScale = Vector3.one;
            btn.anchorMin = btn.anchorMax = new Vector2(0.5f, 1f);
            btn.pivot = new Vector2(0.5f, 0.5f);
            btn.sizeDelta = new Vector2(w, RowHeight);
            btn.anchoredPosition = new Vector2(-RowWidth * 0.5f + w * 0.5f + i * (w + gap), -(y + RowHeight * 0.5f));
            string value = values[i];
            texts[i] = SusuVoicesMenu.Rebind(btn, labels[i], () => set(value)); // the Changed event refreshes the row
            FitLabel(texts[i], 18f);
        }
        refreshers.Add(() =>
        {
            string current = get();
            for (int i = 0; i < n; i++)
            {
                if (texts[i] == null) continue;
                bool selected = values[i] == current;
                texts[i].fontStyle = selected ? texts[i].fontStyle | FontStyles.Underline : texts[i].fontStyle & ~FontStyles.Underline;
                texts[i].alpha = selected ? 1f : 0.45f;
            }
        });
        y += RowHeight + RowGap;
    }

    /// <summary>A checkbox with its label to the right, the label kept inside the row.</summary>
    protected void Check(string label, System.Func<bool> get, System.Action<bool> set)
    {
        if (toggleTemplate == null) { Debug.LogWarning($"[{LogTag}] Toggle template not found - '{label}' skipped."); return; }

        var rect = SusuVoicesMenu.CloneControl(toggleTemplate, content, "Toggle " + label);
        var info = rect.Find("INFO");
        if (info != null) DestroyImmediate(info.gameObject);
        rect.localScale = Vector3.one;
        rect.sizeDelta = new Vector2(RowWidth, ToggleHeight);
        rect.anchoredPosition = new Vector2(0f, -(y + ToggleHeight * 0.5f));

        // Box on the left, vertically centred.
        var box = rect.Find("Background") as RectTransform;
        float boxSize = 30f;
        if (box != null)
        {
            box.anchorMin = box.anchorMax = new Vector2(0f, 0.5f);
            box.pivot = new Vector2(0.5f, 0.5f);
            boxSize = box.sizeDelta.x * box.localScale.x;
            box.anchoredPosition = new Vector2(4f + boxSize * 0.5f, 0f);
        }

        // Label fills the rest of the row.
        var text = rect.Find("Text")?.GetComponent<TMP_Text>() ?? rect.GetComponentInChildren<TMP_Text>(true);
        if (text != null)
        {
            text.text = label;
            var tr = text.rectTransform;
            tr.localScale = Vector3.one;
            tr.anchorMin = new Vector2(0f, 0f);
            tr.anchorMax = new Vector2(1f, 1f);
            tr.pivot = new Vector2(0.5f, 0.5f);
            tr.offsetMin = new Vector2(boxSize + 18f, 0f);
            tr.offsetMax = Vector2.zero;
            text.margin = Vector4.zero;
            text.enableAutoSizing = true;
            text.fontSizeMax = 19f;
            text.fontSizeMin = 12f;
            text.textWrappingMode = TextWrappingModes.NoWrap;
            text.overflowMode = TextOverflowModes.Ellipsis;
            text.alignment = TextAlignmentOptions.MidlineLeft;
        }

        var toggle = rect.GetComponent<Toggle>();
        if (toggle != null)
        {
            toggle.onValueChanged = new Toggle.ToggleEvent();
            toggle.onValueChanged.AddListener(v => set(v));
            refreshers.Add(() => toggle.SetIsOnWithoutNotify(get()));
        }
        y += ToggleHeight;
    }

    /// <summary>A small dimmed line of text (explanations, status).</summary>
    protected void Note(System.Func<string> text)
    {
        var go = Instantiate(titleTemplate.gameObject, content);
        go.name = "Note";
        var rect = (RectTransform)go.transform;
        rect.localScale = Vector3.one;
        rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 1f);
        rect.pivot = new Vector2(0.5f, 0.5f);
        rect.sizeDelta = new Vector2(RowWidth, NoteHeight);
        rect.anchoredPosition = new Vector2(0f, -(y - RowGap * 0.5f + NoteHeight * 0.5f));
        var t = go.GetComponent<TMP_Text>();
        StyleBody(t, 18f);
        t.fontStyle = FontStyles.Italic;
        t.alpha = 0.55f;
        t.overflowMode = TextOverflowModes.Ellipsis;
        t.textWrappingMode = TextWrappingModes.NoWrap;
        refreshers.Add(() => t.text = text());
        y += NoteHeight - RowGap * 0.5f + RowGap;
    }

    static void StyleBody(TMP_Text t, float size)
    {
        t.enableAutoSizing = false;
        t.fontSize = size;
        t.fontStyle = FontStyles.Normal;
        t.characterSpacing = 0f;
        t.margin = Vector4.zero;
        t.alignment = TextAlignmentOptions.MidlineLeft;
        t.richText = false;
        t.raycastTarget = false;
        var jp = SusuVoicesMenu.JapaneseFont();
        if (jp != null) t.font = jp;
    }

    /// <summary>A masked box for an API key. The saved key is never shown: the placeholder says where the key in
    /// use comes from. Typing a key and pressing Enter (or clicking away) saves it; the X forgets the saved one.</summary>
    protected void KeyField(string name, System.Func<SusuAiSettings.KeySource> source, System.Func<string> current, System.Action<string> save)
    {
        const float clear = 44f, gap = 10f;
        float fieldWidth = RowWidth - clear - gap;

        var input = SusuUi.Input(content, name, "", 19f, false, true);
        var rect = (RectTransform)input.transform;
        rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 1f);
        rect.sizeDelta = new Vector2(fieldWidth, RowHeight);
        rect.anchoredPosition = new Vector2(-RowWidth * 0.5f + fieldWidth * 0.5f, -(y + RowHeight * 0.5f));
        input.characterLimit = 300;
        if (input.placeholder is TMP_Text ph) { ph.overflowMode = TextOverflowModes.Ellipsis; ph.textWrappingMode = TextWrappingModes.NoWrap; }
        input.onEndEdit.AddListener(text =>
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            input.SetTextWithoutNotify("");
            save(text.Trim()); // raises Changed, which refreshes the placeholder
        });

        var x = SusuUi.IconButton(content, name + " Forget", SusuUi.CloseIcon, clear, () => save(""));
        var xr = (RectTransform)x.transform;
        xr.anchorMin = xr.anchorMax = new Vector2(0.5f, 1f);
        xr.anchoredPosition = new Vector2(RowWidth * 0.5f - clear * 0.5f, -(y + RowHeight * 0.5f));

        refreshers.Add(() =>
        {
            bool saved = source() == SusuAiSettings.KeySource.Saved;
            float w = saved ? fieldWidth : RowWidth; // the box takes the X's place when there is nothing to forget
            rect.sizeDelta = new Vector2(w, RowHeight);
            rect.anchoredPosition = new Vector2(-RowWidth * 0.5f + w * 0.5f, rect.anchoredPosition.y);
            string key = current();
            string tail = key.Length >= 8 ? key.Substring(key.Length - 4) : "";
            string hint;
            switch (source())
            {
                case SusuAiSettings.KeySource.Saved: hint = "Saved (ends in " + tail + "). Paste to replace"; break;
                case SusuAiSettings.KeySource.Env: hint = "From .env (ends in " + tail + ")"; break;
                default: hint = "Paste your key and press Enter"; break;
            }
            if (input.placeholder is TMP_Text t) t.text = hint;
            x.gameObject.SetActive(saved);
        });
        y += RowHeight + RowGap;
    }

    /// <summary>A plain text box saved as the user types (multi-line boxes take Enter as a new line). While the box
    /// has focus the refresh leaves it alone, so the caret and unsaved spaces are not disturbed.</summary>
    protected void TextField(string name, string placeholder, bool multiline, float height, int limit,
        System.Func<string> get, System.Action<string> set)
    {
        var input = SusuUi.Input(content, name, placeholder, 19f, multiline, false);
        if (multiline) input.lineType = TMP_InputField.LineType.MultiLineNewline;
        else if (input.placeholder is TMP_Text ph) { ph.overflowMode = TextOverflowModes.Ellipsis; ph.textWrappingMode = TextWrappingModes.NoWrap; }
        var rect = (RectTransform)input.transform;
        rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 1f);
        rect.sizeDelta = new Vector2(RowWidth, height);
        rect.anchoredPosition = new Vector2(0f, -(y + height * 0.5f));
        input.characterLimit = limit;
        input.onValueChanged.AddListener(text => set(text));
        input.onEndEdit.AddListener(_ => input.SetTextWithoutNotify(get())); // show what was kept (trimmed)
        refreshers.Add(() => { if (!input.isFocused) input.SetTextWithoutNotify(get()); });
        y += height + RowGap;
    }

    /// <summary>A status line (up to two lines) with a button on its right (no button when buttonText is null).</summary>
    protected void StatusRow(string name, System.Func<string> status, System.Func<string> buttonText, System.Action onClick)
    {
        const float buttonWidth = 150f, gap = 14f;
        float labelWidth = buttonText == null ? RowWidth : RowWidth - buttonWidth - gap;

        var go = Instantiate(titleTemplate.gameObject, content);
        go.name = name;
        var rect = (RectTransform)go.transform;
        rect.localScale = Vector3.one;
        rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 1f);
        rect.pivot = new Vector2(0.5f, 0.5f);
        rect.sizeDelta = new Vector2(labelWidth, RowHeight);
        rect.anchoredPosition = new Vector2(-RowWidth * 0.5f + labelWidth * 0.5f, -(y + RowHeight * 0.5f));
        var label = go.GetComponent<TMP_Text>();
        StyleBody(label, 16f);
        label.enableAutoSizing = true;
        label.fontSizeMax = 16f;
        label.fontSizeMin = 11f;
        label.textWrappingMode = TextWrappingModes.Normal;
        label.overflowMode = TextOverflowModes.Ellipsis;
        label.alpha = 0.75f;

        if (buttonText == null)
        {
            refreshers.Add(() => label.text = status());
            y += RowHeight + RowGap;
            return;
        }

        var button = (RectTransform)Instantiate(buttonTemplate.gameObject, content).transform;
        button.name = name + " Button";
        button.localScale = Vector3.one;
        button.anchorMin = button.anchorMax = new Vector2(0.5f, 1f);
        button.pivot = new Vector2(0.5f, 0.5f);
        button.sizeDelta = new Vector2(buttonWidth, RowHeight);
        button.anchoredPosition = new Vector2(RowWidth * 0.5f - buttonWidth * 0.5f, -(y + RowHeight * 0.5f));
        var buttonLabel = SusuVoicesMenu.Rebind(button, buttonText(), () => onClick());
        FitLabel(buttonLabel, 17f);

        refreshers.Add(() =>
        {
            label.text = status();
            if (buttonLabel != null) buttonLabel.text = buttonText();
        });
        y += RowHeight + RowGap;
    }

    /// <summary>A dropdown over a list of options read again on every refresh. A value set elsewhere (.env, an
    /// older version) that is not in the list is added at the end, so it is never silently replaced.</summary>
    protected TMP_Dropdown Picker(string name, System.Func<SusuAiSettings.Option[]> options,
        System.Func<string> get, System.Action<string> set)
    {
        var dropdown = SusuUi.Dropdown(content, name);
        if (dropdown == null) { Debug.LogWarning($"[{LogTag}] Dropdown template not found - {name} skipped."); return null; }

        var rect = (RectTransform)dropdown.transform;
        float scale = Mathf.Max(0.01f, rect.localScale.x);
        float height = RowHeight; // as tall as the other boxes
        rect.sizeDelta = new Vector2(RowWidth / scale, height / scale);
        SusuUi.FitDropdownRows(dropdown, RowWidth / scale);
        rect.anchoredPosition = new Vector2(0f, -(y + height * 0.5f));

        var ids = new List<string>();
        void Fill()
        {
            string current = get();
            ids.Clear();
            var labels = new List<string>();
            foreach (var o in options()) { ids.Add(o.id); labels.Add(o.label); }
            if (!ids.Contains(current)) { ids.Add(current); labels.Add(current + " (custom)"); }
            dropdown.ClearOptions();
            dropdown.AddOptions(labels);
            dropdown.SetValueWithoutNotify(ids.IndexOf(current));
            dropdown.RefreshShownValue();
        }
        dropdown.onValueChanged.AddListener(i => { if (i >= 0 && i < ids.Count) set(ids[i]); });
        refreshers.Add(Fill);
        y += height + RowGap;
        return dropdown;
    }

    // ---------- Radial menu ----------

    /// <summary>Adds a slice to the right-click radial menu, copied from the slice with id
    /// <paramref name="templateId"/> and placed after <paramref name="afterId"/> (else after the template).
    /// <typeparamref name="THook"/> re-attaches the action on the copies the menu makes each time it opens.
    /// Returns true once there is nothing more to try.</summary>
    protected bool AddRadialSlice<THook>(string templateId, string afterId, string id, string sliceName, Sprite icon)
        where THook : Component
    {
        bool added = false;
        foreach (var selector in Resources.FindObjectsOfTypeAll<Xamin.CircleSelector>())
        {
            if (!selector.gameObject.scene.IsValid() || selector.Buttons == null) continue;

            GameObject template = selector.Buttons.Find(b => b != null && SusuVoicesMenu.IdOf(b) == templateId);
            if (template == null) continue;
            if (selector.Buttons.Exists(b => b != null && SusuVoicesMenu.IdOf(b) == id)) { added = true; continue; }
            if (selector.Buttons.Count >= Xamin.CircleSelector.MaxButtons)
            {
                Debug.LogWarning($"[{LogTag}] The radial menu is full ({selector.Buttons.Count} buttons); the slice was not added.");
                added = true; // nothing more to try
                continue;
            }

            var slice = Instantiate(template, template.transform.parent);
            slice.name = sliceName;
            foreach (var hook in slice.GetComponents<SusuChatRadialHook>()) DestroyImmediate(hook); // copied from the chat slice
            var button = slice.GetComponent<Xamin.Button>();
            button.id = id;
            button.action = new UnityEngine.Events.UnityEvent(); // drop the copied action
            button.unlocked = true;
            button.image = icon;
            var img = slice.GetComponent<Image>();
            if (img != null) img.sprite = icon;
            slice.AddComponent<THook>();

            GameObject after = selector.Buttons.Find(b => b != null && SusuVoicesMenu.IdOf(b) == afterId) ?? template;
            selector.Buttons.Insert(selector.Buttons.IndexOf(after) + 1, slice);
            added = true;
            Debug.Log($"[{LogTag}] {sliceName} slice added to the radial menu.");
        }
        return added;
    }
}

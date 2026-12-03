using UnityEditor;
using UnityEngine;

namespace NativeProfiler
{
    /// <summary>
    /// Toolbar popup listing the hidden call stack entries: a checkbox to toggle each one, its mode
    /// (hide just the frame, or the frame and everything it calls) and a button to remove it from the list.
    /// </summary>
    internal sealed class HiddenRulesPopup : PopupWindowContent
    {
        const float k_Width = 560;
        const float k_RowHeight = 20;
        const int k_MaxVisibleRows = 16;

        static readonly GUIContent[] k_Modes =
        {
            new GUIContent("Frame", "Hide just this frame: its time is charged to its caller."),
            new GUIContent("Subtree", "Drop every sample going through it: the frame and everything it calls disappear."),
        };

        Vector2 m_Scroll;

        public override Vector2 GetWindowSize()
        {
            var rows = Mathf.Clamp(HideRules.Rules.Count, 1, k_MaxVisibleRows);
            return new Vector2(k_Width, 24 + rows * k_RowHeight + 30);
        }

        public override void OnGUI(Rect rect)
        {
            GUILayout.Label("Hidden call stack entries (all captures)", EditorStyles.boldLabel);
            var rules = HideRules.Rules;
            if (rules.Count == 0)
            {
                EditorGUILayout.HelpBox("Nothing hidden. Right-click a row in the call tree to hide a function or a module.", MessageType.None);
                return;
            }

            HideRule remove = null;
            m_Scroll = EditorGUILayout.BeginScrollView(m_Scroll);
            foreach (var rule in rules)
            {
                using (new EditorGUILayout.HorizontalScope(GUILayout.Height(k_RowHeight)))
                {
                    EditorGUI.BeginChangeCheck();
                    var enabled = EditorGUILayout.Toggle(rule.enabled, GUILayout.Width(16));
                    var mode = (HideMode)EditorGUILayout.Popup((int)rule.mode, k_Modes, GUILayout.Width(70));
                    if (EditorGUI.EndChangeCheck())
                    {
                        rule.enabled = enabled;
                        rule.mode = mode;
                        HideRules.Save();
                    }

                    var tooltip = rule.wholeModule ? $"Every function of {rule.module}" : $"{rule.function}\n{rule.module}";
                    using (new EditorGUI.DisabledScope(!rule.enabled))
                    {
                        GUILayout.Label(new GUIContent(rule.Label, tooltip), GUILayout.MinWidth(100), GUILayout.ExpandWidth(true));
                        if (!rule.wholeModule)
                            GUILayout.Label(rule.module, EditorStyles.miniLabel, GUILayout.Width(120));
                    }
                    if (GUILayout.Button(new GUIContent("✕", "Remove from the list"), EditorStyles.miniButton, GUILayout.Width(22)))
                        remove = rule;
                }
            }
            EditorGUILayout.EndScrollView();
            if (remove != null)
                HideRules.Remove(remove);

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Enable All", EditorStyles.miniButtonLeft))
                    HideRules.SetAllEnabled(true);
                if (GUILayout.Button("Disable All", EditorStyles.miniButtonMid))
                    HideRules.SetAllEnabled(false);
                if (GUILayout.Button("Clear", EditorStyles.miniButtonRight))
                    HideRules.Clear();
                GUILayout.FlexibleSpace();
            }
        }
    }
}

using Microsoft.Windows.ApplicationModel.Resources;

namespace VoiceMore.App.Helpers;

/// <summary>
/// Safe localization accessor backed by <see cref="ResourceManager"/> (<c>Strings/zh-CN/Resources.resw</c>)
/// with a complete in-memory fallback dictionary so unpackaged execution never throws when PRI indexing
/// is unavailable or when invoked under non-Chinese system locales.
/// </summary>
public static class UiStrings
{
    private static readonly Lazy<ResourceManager?> LazyManager = new(
        CreateResourceManagerSafe,
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Dictionary<string, string> Fallbacks = new(StringComparer.Ordinal)
    {
        ["AppTitle"] = "Voice More",
        ["Nav_Overview"] = "概览",
        ["Nav_History"] = "历史记录",
        ["Nav_Dictionary"] = "个人词典",
        ["Nav_WritingStyle"] = "写作风格",
        ["Nav_Settings"] = "设置",
        ["Nav_CollapsePane"] = "收起导航",
        ["Nav_ExpandPane"] = "展开导航",
        ["Search_Label"] = "搜索",
        ["Search_Clear"] = "清除搜索",
        ["Search_PlaceholderGlobal"] = "搜索历史、词典和设置",
        ["Search_PlaceholderHistory"] = "搜索历史记录",
        ["Search_PlaceholderDictionary"] = "搜索个人词典",
        ["Search_NoMatch"] = "没有匹配的结果",
        ["Search_SuggestionsLabel"] = "搜索建议",
        ["Settings_Home"] = "设置",
        ["Settings_General"] = "常规",
        ["Settings_Audio"] = "音频",
        ["Settings_Keys"] = "快捷键与翻译",
        ["Settings_Input"] = "输入",
        ["Settings_Models"] = "AI 模型",
        ["Settings_About"] = "关于",
        ["Settings_BackTooltip"] = "返回设置（Alt+←）",
        ["Toast_Deleted"] = "已删除",
        ["Toast_Undo"] = "撤销",
        ["Toast_Connected"] = "已连接",
        ["Toast_ModelsReady"] = "模型准备好了",
        ["Toast_ModelDownloaded"] = "模型已下载",
        ["Toast_AudioExported"] = "录音已导出",
        ["Toast_Repolished"] = "已重新润色",
        ["Toast_Retranscribed"] = "已重新识别",
        ["Toast_StyleUpdated"] = "已更新",
        ["Toast_StyleReset"] = "已重置",
        ["Toast_ImportEmpty"] = "没有新词条",
        ["History_FailedPreview"] = "还没有识别，录音已保留",
        ["History_IncognitoBanner"] = "无痕模式已开启，新的听写不会保存。",
        ["History_IncognitoEmptyHint"] = "无痕模式已开启，新的听写不会保存",
        ["History_Repolishing"] = "正在重新润色…",
        ["History_Retranscribing"] = "正在重新识别…",
        ["History_Today"] = "今天",
        ["History_Yesterday"] = "昨天",
        ["Mode_All"] = "全部",
        ["Mode_Dictation"] = "听写",
        ["Mode_Translation"] = "翻译",
        ["Mode_SelectionEdit"] = "改写",
        ["Mode_SelectionEditFull"] = "选区改写",
        ["View_Final"] = "成稿",
        ["View_Diff"] = "对照",
        ["View_Raw"] = "原话",
        ["Overview_Range7"] = "7 天",
        ["Overview_Range30"] = "30 天",
        ["Overview_Recent"] = "最近",
        ["Overview_ViewAll"] = "查看全部",
        ["Overview_TopApps"] = "常用应用",
        ["Overview_NoData"] = "还没有数据",
        ["Cue_NeedMic"] = "需要麦克风权限",
        ["Cue_NoRightFn"] = "还没收到过右 Fn",
        ["Cue_ImeNotEnabled"] = "输入法未启用",
        ["Common_Cancel"] = "取消",
        ["Common_Save"] = "保存",
        ["Common_Delete"] = "删除",
        ["Common_Copy"] = "复制",
        ["Common_Edit"] = "编辑",
        ["Common_More"] = "更多",
        ["Common_DismissNotice"] = "不再提示",
    };

    public static string Get(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return string.Empty;
        }

        try
        {
            ResourceManager? manager = LazyManager.Value;
            if (manager is not null)
            {
                ResourceCandidate? candidate = manager.MainResourceMap.TryGetValue($"Resources/{key}");
                if (candidate is not null && !string.IsNullOrEmpty(candidate.ValueAsString))
                {
                    return candidate.ValueAsString;
                }
            }
        }
        catch
        {
            // Fall through to safe in-memory zh-CN fallback dictionary.
        }

        return Fallbacks.TryGetValue(key, out string? fallback) ? fallback : key;
    }

    private static ResourceManager? CreateResourceManagerSafe()
    {
        try
        {
            return new ResourceManager();
        }
        catch
        {
            return null;
        }
    }
}

using System;
using System.Runtime.InteropServices;

namespace Caiqelle.Services.Actions
{
    /// <summary>
    /// UI Automation COM インターフェースとプロパティ定数の共通定義
    /// </summary>
    internal static class UiaInterop
    {
        public static readonly Guid ClsidCUIAutomation = new("FF48DBA4-60EF-4201-AA87-54103EEF594E");

        // ControlType IDs
        public const int ControlTypeEdit = 50004;
        public const int ControlTypeDocument = 50030;

        // TreeScope
        public const int TreeScopeSubtree = 7;

        // Pattern IDs
        public const int PatternIdValue = 10002;
        public const int PatternIdText = 10014;

        // Property IDs
        public const int PropBoundingRectangle = 30001;
        public const int PropControlType = 30003;
        public const int PropName = 30005;
        public const int PropIsEnabled = 30010;
        public const int PropAutomationId = 30011;
        public const int PropClassName = 30012;
        public const int PropHelpText = 30013;
        public const int PropLabeledBy = 30018;
        public const int PropIsPassword = 30019;
        public const int PropIsOffscreen = 30022;
        public const int PropValueValue = 30045;
        public const int PropValueIsReadOnly = 30046;
        public const int PropAriaRole = 30101;

        public static IUIAutomation? CreateAutomation()
        {
            try
            {
                var uiaType = Type.GetTypeFromCLSID(ClsidCUIAutomation);
                if (uiaType == null) return null;
                return Activator.CreateInstance(uiaType) as IUIAutomation;
            }
            catch
            {
                return null;
            }
        }

        public static void ReleaseComSafely(object? comObj)
        {
            if (comObj != null && Marshal.IsComObject(comObj))
            {
                try { Marshal.ReleaseComObject(comObj); } catch { }
            }
        }

        public static string? GetStringProperty(IUIAutomationElement elem, int propertyId)
        {
            try
            {
                elem.GetCurrentPropertyValue(propertyId, out object? val);
                return val as string;
            }
            catch
            {
                return null;
            }
        }

        public static bool GetBoolProperty(IUIAutomationElement elem, int propertyId, bool defaultValue = false)
        {
            try
            {
                elem.GetCurrentPropertyValue(propertyId, out object? val);
                return val is bool b ? b : defaultValue;
            }
            catch
            {
                return defaultValue;
            }
        }

        public static int GetIntProperty(IUIAutomationElement elem, int propertyId, int defaultValue = 0)
        {
            try
            {
                elem.GetCurrentPropertyValue(propertyId, out object? val);
                return val is int i ? i : defaultValue;
            }
            catch
            {
                return defaultValue;
            }
        }

        public static bool TryGetBoundingRect(IUIAutomationElement elem, out double left, out double top, out double width, out double height)
        {
            left = top = width = height = 0;
            try
            {
                elem.GetCurrentPropertyValue(PropBoundingRectangle, out object? rectObj);
                if (rectObj is double[] r && r.Length >= 4 &&
                    double.IsFinite(r[0]) && double.IsFinite(r[1]) &&
                    double.IsFinite(r[2]) && double.IsFinite(r[3]))
                {
                    left = r[0];
                    top = r[1];
                    width = r[2];
                    height = r[3];
                    return width > 0 && height > 0;
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// 要素から安全にテキスト値を取得する（パスワード欄は呼び出し側で除外すること）
        /// </summary>
        public static string? TryReadElementText(IUIAutomationElement elem, int maxLength = 512)
        {
            // 1. ValueValue プロパティから直接取得
            string? val = GetStringProperty(elem, PropValueValue);
            if (!string.IsNullOrEmpty(val))
            {
                return val.Length > maxLength ? val[^maxLength..] : val;
            }

            // 2. ValuePattern から取得
            object? valuePatternObj = null;
            try
            {
                valuePatternObj = elem.GetCurrentPattern(PatternIdValue);
                if (valuePatternObj is IUIAutomationValuePattern vp)
                {
                    val = vp.CurrentValue;
                    if (!string.IsNullOrEmpty(val))
                    {
                        return val.Length > maxLength ? val[^maxLength..] : val;
                    }
                }
            }
            catch { }
            finally
            {
                ReleaseComSafely(valuePatternObj);
            }

            // 3. TextPattern (DocumentRange) から取得（RichEdit / contenteditable 等）
            object? textPatternObj = null;
            IUIAutomationTextRange? range = null;
            try
            {
                textPatternObj = elem.GetCurrentPattern(PatternIdText);
                if (textPatternObj is IUIAutomationTextPattern tp)
                {
                    range = tp.DocumentRange;
                    if (range != null)
                    {
                        // 長大なドキュメントでも負荷を抑えるため上限文字数を指定
                        string? text = range.GetText(Math.Max(maxLength, 2048));
                        if (!string.IsNullOrEmpty(text))
                        {
                            return text.Length > maxLength ? text[^maxLength..] : text;
                        }
                    }
                }
            }
            catch { }
            finally
            {
                ReleaseComSafely(range);
                ReleaseComSafely(textPatternObj);
            }

            return null;
        }
    }

    [ComImport, Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomation
    {
        void CompareElements();
        void CompareRuntimeIds();
        void GetRootElement();
        [return: MarshalAs(UnmanagedType.Interface)]
        IUIAutomationElement? ElementFromHandle(IntPtr hwnd);
        void ElementFromPoint();
        [return: MarshalAs(UnmanagedType.Interface)]
        IUIAutomationElement? GetFocusedElement();
        void GetRootElementBuildCache();
        void ElementFromHandleBuildCache();
        void ElementFromPointBuildCache();
        void GetFocusedElementBuildCache();
        void CreateTreeWalker();
        void GetControlViewWalker();
        void GetContentViewWalker();
        void GetRawViewWalker();
        void GetRawViewCondition();
        void GetControlViewCondition();
        void GetContentViewCondition();
        void CreateCacheRequest();
        void CreateTrueCondition();
        void CreateFalseCondition();
        [return: MarshalAs(UnmanagedType.Interface)]
        IUIAutomationCondition CreatePropertyCondition(int propertyId, object value);
    }

    [ComImport, Guid("352FFBA8-0973-437C-A61F-F64CAFD81DF9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationCondition { }

    [ComImport, Guid("14314595-B4BC-4055-95F2-58F2E42C9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationElementArray
    {
        int Length { get; }
        [return: MarshalAs(UnmanagedType.Interface)]
        IUIAutomationElement? GetElement(int index);
    }

    [ComImport, Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationElement
    {
        void SetFocus();
        void GetRuntimeId();
        void FindFirst();
        [return: MarshalAs(UnmanagedType.Interface)]
        IUIAutomationElementArray? FindAll(int scope, IUIAutomationCondition condition);
        void FindFirstBuildCache();
        void FindAllBuildCache();
        void BuildUpdatedCache();
        void GetCurrentPropertyValue(int propertyId, [MarshalAs(UnmanagedType.Struct)] out object? retVal);
        void GetCurrentPropertyValueEx();
        void GetCachedPropertyValue();
        void GetCachedPropertyValueEx();
        [return: MarshalAs(UnmanagedType.Interface)]
        object? GetCurrentPatternAs(int patternId, ref Guid riid);
        [return: MarshalAs(UnmanagedType.Interface)]
        object? GetCachedPatternAs(int patternId, ref Guid riid);
        [return: MarshalAs(UnmanagedType.IUnknown)]
        object? GetCurrentPattern(int patternId);
    }

    [ComImport, Guid("A94CD8B1-0844-4CD6-9D2D-640537AB39E9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationValuePattern
    {
        void SetValue([MarshalAs(UnmanagedType.BStr)] string val);
        string CurrentValue { [return: MarshalAs(UnmanagedType.BStr)] get; }
    }

    [ComImport, Guid("32EBA289-3583-42C9-9C59-3B6D9A1E9B6A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationTextPattern
    {
        void RangeFromPoint();
        void RangeFromChild();
        void GetSelection();
        void GetVisibleRanges();
        IUIAutomationTextRange? DocumentRange { [return: MarshalAs(UnmanagedType.Interface)] get; }
        int SupportedTextSelection { get; }
    }

    [ComImport, Guid("A543CC6A-F4AE-494B-8239-C814481187A8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationTextRange
    {
        void Clone();
        void Compare();
        void CompareEndpoints();
        void ExpandToEnclosingUnit();
        void FindAttribute();
        void FindText();
        void GetAttributeValue();
        void GetBoundingRectangles();
        void GetEnclosingElement();
        [return: MarshalAs(UnmanagedType.BStr)]
        string? GetText(int maxLength);
    }
}

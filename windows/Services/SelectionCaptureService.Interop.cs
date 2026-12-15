using System;
using System.Runtime.InteropServices;

namespace VoiceTyper.Services;

internal sealed partial class SelectionCaptureService
{
    // ─── 最小原生 COM UIAutomation 声明（严格对齐 UIAutomationClient.h vtable 顺序） ──

    [ComImport, Guid("E22AD333-B25F-460C-83D0-0581107395C9")]
    private class CUIAutomation8 { }

    [ComImport, Guid("FF48DBA4-60EF-4201-AA87-54103EEF594E")]
    private class CUIAutomation { }

    [ComImport, Guid("352FFBA8-0973-437C-A61F-F64CAFD81DF9")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationCondition { }

    [ComImport, Guid("4042C624-389C-4AFC-A630-9DF854A541FC")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationTreeWalker
    {
        IUIAutomationElement? GetParentElement(IUIAutomationElement element);
    }

    [ComImport, Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomation
    {
        void _Slot0_CompareElements();
        void _Slot1_CompareRuntimeIds();
        void _Slot2_GetRootElement();
        IUIAutomationElement? ElementFromHandle(IntPtr hwnd);
        void _Slot4_ElementFromPoint();
        IUIAutomationElement? GetFocusedElement();
        void _Slot6_GetRootElementBuildCache();
        void _Slot7_ElementFromHandleBuildCache();
        void _Slot8_ElementFromPointBuildCache();
        void _Slot9_GetFocusedElementBuildCache();
        void _Slot10_CreateTreeWalker();
        IUIAutomationTreeWalker? ControlViewWalker { get; }
        void _Slot12_ContentViewWalker();
        void _Slot13_RawViewWalker();
        void _Slot14_RawViewCondition();
        void _Slot15_ControlViewCondition();
        void _Slot16_ContentViewCondition();
        void _Slot17_CreateCacheRequest();
        void _Slot18_CreateTrueCondition();
        void _Slot19_CreateFalseCondition();
        IUIAutomationCondition? CreatePropertyCondition(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value);
    }

    /// <summary>
    /// <c>IUIAutomation2</c>（继承自 <c>IUIAutomation</c> 的 55 个方法：vtable 索引 3..57，扩展属性位于 58..63）。
    /// </summary>
    [ComImport, Guid("34723AFF-0C9D-49D0-9896-7AB52DF8CD8A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomation2
    {
        void _Base00(); void _Base01(); void _Base02(); void _Base03(); void _Base04();
        void _Base05(); void _Base06(); void _Base07(); void _Base08(); void _Base09();
        void _Base10(); void _Base11(); void _Base12(); void _Base13(); void _Base14();
        void _Base15(); void _Base16(); void _Base17(); void _Base18(); void _Base19();
        void _Base20(); void _Base21(); void _Base22(); void _Base23(); void _Base24();
        void _Base25(); void _Base26(); void _Base27(); void _Base28(); void _Base29();
        void _Base30(); void _Base31(); void _Base32(); void _Base33(); void _Base34();
        void _Base35(); void _Base36(); void _Base37(); void _Base38(); void _Base39();
        void _Base40(); void _Base41(); void _Base42(); void _Base43(); void _Base44();
        void _Base45(); void _Base46(); void _Base47(); void _Base48(); void _Base49();
        void _Base50(); void _Base51(); void _Base52(); void _Base53(); void _Base54();
        int GetAutoSetFocus();
        void SetAutoSetFocus(int autoSetFocus);
        uint GetConnectionTimeout();
        void SetConnectionTimeout(uint timeout);
        uint GetTransactionTimeout();
        void SetTransactionTimeout(uint timeout);
    }

    [ComImport, Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElement
    {
        void _Slot0_SetFocus();
        void _Slot1_GetRuntimeId();
        IUIAutomationElement? FindFirst(int scope, IUIAutomationCondition condition);
        void _Slot3_FindAll();
        void _Slot4_FindFirstBuildCache();
        void _Slot5_FindAllBuildCache();
        void _Slot6_BuildUpdatedCache();
        [return: MarshalAs(UnmanagedType.Struct)]
        object? GetCurrentPropertyValue(int propertyId);
        [return: MarshalAs(UnmanagedType.Struct)]
        object? GetCurrentPropertyValueEx(int propertyId, int ignoreDefaultValue);
        void _Slot9_GetCachedPropertyValue();
        void _Slot10_GetCachedPropertyValueEx();
        void _Slot11_GetCurrentPatternAs();
        void _Slot12_GetCachedPatternAs();
        [return: MarshalAs(UnmanagedType.IUnknown)]
        object? GetCurrentPattern(int patternId);
    }

    [ComImport, Guid("32EBA289-3583-42C9-9C59-3B6D9A1E9B6A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationTextPattern
    {
        void _Slot0_RangeFromPoint();
        void _Slot1_RangeFromChild();
        IUIAutomationTextRangeArray? GetSelection();
    }

    [ComImport, Guid("6552B038-AE05-40C8-ABFD-AA08352AAB86")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationTextChildPattern
    {
        IUIAutomationElement? TextContainer { get; }
        IUIAutomationTextRange? TextRange { get; }
    }

    [ComImport, Guid("CE4AE76A-E717-4C98-81EA-47371D028EB6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationTextRangeArray
    {
        int Length { get; }
        IUIAutomationTextRange? GetElement(int index);
    }

    [ComImport, Guid("A543CC6A-F4AE-494B-8239-C814481187A8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationTextRange
    {
        void _Slot0_Clone();
        void _Slot1_Compare();
        int CompareEndpoints(int sourceEndpoint, IUIAutomationTextRange target, int targetEndpoint);
        void _Slot3_ExpandToEnclosingUnit();
        void _Slot4_FindAttribute();
        void _Slot5_FindText();
        [return: MarshalAs(UnmanagedType.Struct)]
        object? GetAttributeValue(int attributeId);
        void _Slot7_GetBoundingRectangles();
        IUIAutomationElement? GetEnclosingElement();
        [return: MarshalAs(UnmanagedType.BStr)]
        string? GetText(int maxLength);
    }
}

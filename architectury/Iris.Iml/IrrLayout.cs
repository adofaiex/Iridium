using UnityEngine;

namespace Iris.Iml
{
    public enum IrrContStyle { None, Padding, Background }
    public enum IrrButStyle { Element, Primary }
    public enum IrrTextStyle { Normal, Subtitle, Title, Secondary }
    public enum IrrIconStyle { Information, Success, Warning, Error, Stop }

    public interface IIrrLayout
    {
        void BeginHorizontal(IrrContStyle style, GUILayoutOption[] options);
        void BeginVertical(IrrContStyle style, GUILayoutOption[] options);
        void End();
        bool Button(string text, IrrButStyle style);
        void Text(string text, IrrTextStyle style);
        bool? Switch(bool on);
        bool? Checkbox(bool on);
        void Separator();
        void Space(double size);
        void Fill();
        string? TextField(string content);

        /// <summary>
        /// 带 placeholder 提示与固定宽度的文本框（可选参数为空时退化为普通 TextField）。
        /// hint = 空内容时显示的灰色提示；width = 固定宽度（像素，null 时撑满）。
        /// 返回 null 表示内容未变化。
        /// </summary>
        string? TextField(string content, string? hint, int? width);
        bool Icon(IrrIconStyle style);

        /// <summary>
        /// 超链接文字（下划线+主题色）。点击后由实现方负责打开 <paramref name="url"/>。
        /// </summary>
        void Link(string text, string url);
    }
}

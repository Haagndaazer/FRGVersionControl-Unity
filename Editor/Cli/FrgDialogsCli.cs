using FRGVersionControl.UI.Dialogs;
using Unity.Pipeline.Commands;

namespace FRGVersionControl.Cli
{
    /// <summary>
    /// Unity CLI commands for FRG Version Control's dialogs. This assembly compiles only when the project
    /// has Unity's Pipeline package (the version range is in the assembly definition's version defines),
    /// and the commands declare their effect where the package supports it. The commands run off the main
    /// thread, so they answer while a dialog is blocking Unity. Closing only ever gives a dialog's safe
    /// answer.
    /// </summary>
    public static class FrgDialogsCli
    {
        private const string ListDescription = "List FRG Version Control's open dialogs and notices as JSON (id, kind, severity, title, message, buttons, safe button, seconds open).";
        private const string CloseDescription = "Close an FRG Version Control dialog or notice with its safe answer. It never presses any other button.";

#if FRG_PIPELINE_HAS_EFFECT
        [CliCommand("frg_dialogs", ListDescription, MainThreadRequired = false, Effect = CommandEffect.ReadOnly)]
#else
        [CliCommand("frg_dialogs", ListDescription, MainThreadRequired = false)]
#endif
        public static string List() => FrgDialogs.ListJson();

#if FRG_PIPELINE_HAS_EFFECT
        [CliCommand("frg_dialog_close", CloseDescription, MainThreadRequired = false, Effect = CommandEffect.Idempotent)]
#else
        [CliCommand("frg_dialog_close", CloseDescription, MainThreadRequired = false)]
#endif
        public static string Close([CliArg("id", "The dialog's id from frg_dialogs, or all", Required = true)] string id) => FrgDialogs.RequestClose(id);
    }
}

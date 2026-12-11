namespace RevitBatchLocalOpen
{
    internal static class DialogPolicy
    {
        internal const string UnresolvedReferences = "TaskDialog_Unresolved_References";
        internal const int IgnoreUnresolvedReferences = 1002;
        internal const int Ok = 1;
        internal const int Cancel = 2;
        internal const int Abort = 3;
        internal const int No = 7;
        internal const int Close = 8;

        internal static int MessageBoxResult(int dialogType)
        {
            // The low nibble of a Win32 MessageBox style identifies the button set.
            switch (dialogType & 0xF)
            {
                case 0: // MB_OK
                    return Ok;
                case 1: // MB_OKCANCEL
                case 3: // MB_YESNOCANCEL
                case 5: // MB_RETRYCANCEL
                case 6: // MB_CANCELTRYCONTINUE
                    return Cancel;
                case 2: // MB_ABORTRETRYIGNORE
                    return Abort;
                case 4: // MB_YESNO
                    return No;
                default:
                    return 0;
            }
        }
    }
}

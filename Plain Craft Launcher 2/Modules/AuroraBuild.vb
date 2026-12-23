'仅用于本地编译。CI 通过 AuroraBuildFile 指定单独生成的文件，不改动源码。
Friend Module AuroraBuild
    Friend Const Revision As String = ""
    Friend Const MicrosoftClientId As String = ModBase.PclMicrosoftClientId
    Friend Const CurseForgeKey As String = "" '留空时默认解码并使用 ModBase.PclCurseForgeKeyBase64
End Module

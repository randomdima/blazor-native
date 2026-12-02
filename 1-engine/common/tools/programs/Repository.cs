// The repository's root for the file-based programs, which take this file by `#:include`: the folder holding global.json
// above the program, as the tests' Repository finds it from their assembly.

using System;
using System.IO;

static class Repository
{
    public static readonly string Root = Find();

    static string Find()
    {
        for (var folder = new DirectoryInfo((string)AppContext.GetData("EntryPointFileDirectoryPath")); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "global.json")))
                return folder.FullName;
        throw new InvalidOperationException("not inside the repository");
    }
}

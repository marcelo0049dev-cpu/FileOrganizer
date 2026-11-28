# FileOrganizer

A small command-line tool for Linux (written for Arch Linux) that tidies up your home directory. It scans the folders inside `~/`, finds files by type (videos, audio, PDFs, Office documents, executables, torrents...) and moves them into folders named after their type.

## Features

- Sorts files into folders by type, creating any missing destination folder automatically.
- **Dry run by default**: nothing is moved until you pass `--apply`.
- Choose exactly which formats to handle with `only`, or skip some with `except`.
- Reports every file by name, the folder it comes from and the folder it goes to.
- Never overwrites: if a file with the same name already exists, the new one becomes `name (1).ext`, `name (2).ext`, and so on.
- Ignores hidden files and folders (names starting with `.`) and symbolic links.
- Respects your system folders from `~/.config/user-dirs.dirs` (`Videos`, `Music`, `Documents`, `Downloads`, `Pictures`), with sensible fallbacks.
- Handles errors per file (permission denied, path too long, disk full, file removed meanwhile) without stopping the whole run.
- Ctrl+C stops it cleanly.

## Requirements

- Linux (tested design target: Arch Linux)
- .NET SDK 8 or newer, only needed to build it

```bash
sudo pacman -S dotnet-sdk
```

## Build and install

From the project folder (the one with `Program.cs` and the `.csproj`):

```bash
dotnet publish -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o publish
install -Dm755 publish/FileOrganizer ~/.local/bin/fileorganizer
```

Make sure `~/.local/bin` is in your `PATH`:

```bash
echo 'export PATH="$HOME/.local/bin:$PATH"' >> ~/.bashrc
source ~/.bashrc
```

To update after changing the code, run the same two commands again.

If the build complains about the target framework, change `net8.0` in the `.csproj` to the major version shown by `dotnet --version`.

## Usage

```
fileorganizer [only <formats> | except <formats>] [--apply] [-r]
fileorganizer help
```

| Argument | Description |
|---|---|
| `help`, `-h`, `--help` | Shows the full help and exits. |
| `only <formats>` | Organizes **only** the listed formats; everything else is ignored. Works with any extension, even outside the default categories. |
| `except <formats>` | Normal behavior, but the listed formats are ignored. Cannot be combined with `only`. |
| `--apply` | Actually moves the files. Without it the tool only prints what would happen. |
| `-r`, `--recursive` | Also scans subfolders. Files already inside their destination folder stay where they are. |

### Specifying formats

`<formats>` can be a single extension (`pdf`, `.pdf` or `*.pdf`) or a list in braces (`'{*.jpg, *.exe}'` or `'{jpg,exe}'`).

**Always quote the list.** Otherwise your shell expands `*.jpg` into the files of the current folder before the program sees it.

### Examples

```bash
fileorganizer                                   # dry run, all default formats
fileorganizer --apply                           # move everything for real
fileorganizer only pdf                          # dry run, PDFs only
fileorganizer only '{*.jpg, *.exe}' --apply     # move only jpg and exe files
fileorganizer except '{*.mp4, *.mkv}' --apply   # everything except mp4 and mkv
fileorganizer --apply -r                        # include subfolders
```

Sample output:

```
[Videos] lecture1.mp4
        from: /home/mike/Downloads
        to:   /home/mike/Videos

Done: 1 would be moved, 0 already in place, 0 inaccessible folders, 0 errors.
```

## Categories and destinations

Handled by default (no filter, or with `except`):

| Category | Extensions | Destination |
|---|---|---|
| Videos | mp4 mkv avi mov wmv flv webm m4v mpg mpeg 3gp | `~/Videos` |
| Audio | mp3 wav flac ogg oga m4a aac opus wma aiff mid | `~/Music` |
| PDF | pdf | `~/Documents/pdf` |
| Word | doc docx dot dotx odt rtf | `~/Documents/word` |
| Excel | xls xlsx xlsm ods csv | `~/Documents/excel` |
| PowerPoint | ppt pptx pps ppsx odp | `~/Documents/powerpoint` |
| Executables | exe msi AppImage run | `~/Downloads/executables` |
| Torrents | torrent | `~/Downloads/torrents` |

Extra categories, only used when requested with `only`:

| Category | Extensions | Destination |
|---|---|---|
| Images | jpg jpeg png gif bmp webp svg tiff heic ico | `~/Pictures` |
| Archives | zip rar 7z tar gz xz zst bz2 | `~/Downloads/archives` |

With `only`, a format that has no category (for example `only xyz`) goes to `~/Downloads/xyz`.

Destination folders follow your XDG user directories, so if your `Videos` folder lives elsewhere, that location is used.

## How it works

1. Finds your home directory and lists the folders directly inside it (hidden ones are skipped).
2. For each folder, looks at its files and matches their extension against the active filter.
3. Skips files that are already in their destination.
4. Creates the destination folder if needed and moves the file, picking a free name if there is a conflict.
5. Prints a summary with the number of moved files, files already in place, inaccessible folders and errors.

The exit code is `0` when everything went well and `1` if there were errors.

## Safety tips

- Run without `--apply` first and check the `from` and `to` lines.
- Scanning is limited to folders inside your home directory; loose files directly in `~/` are not touched.
- Nothing is ever deleted or overwritten.
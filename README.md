<p align="center"><img src="assets/paperhawk-256.png" width="128" alt="PaperHawk icon"></p>

# PaperHawk

A free PDF viewer and editor for Windows from **Bytehawk Studio**, part of the Hawk suite. It does the job of Adobe Acrobat: read, search, comment on, fill in, sign, organize, combine, convert and protect PDFs. It uses Bytehawk's Hawkline look (the same left sidebar as Guardrail EHS, WillowWallet, NoteHawk and PlanHawk).

> **0.2.0:** PaperHawk works with your own PDFs: read, find, select and copy, comment, fill in and sign, edit, organize, combine, create, export, compress, protect, redact, recognize text in scans, read aloud and print. Editing the text already in a PDF and exporting to Office formats are still coming soon.

## What it does

- **Open** PDFs with Open file (Ctrl+O), by dropping them on the window, from Explorer, or from the recent files list. Password-protected PDFs ask for the password.
- **Read:** thumbnails, bookmarks, zoom from 25% to 400% (fit width Ctrl+2, fit page Ctrl+0, actual size Ctrl+1, Ctrl+mouse wheel), one or two pages, rotate the view, hand tool (H).
- **Find** (Ctrl+F), with every match highlighted and listed.
- **Select and copy** text; highlight, underline or strike it through.
- **Comment:** sticky notes, highlights, drawings and boxes, saved as standard PDF comments.
- **Fill & Sign:** text, dates, check marks and your saved signature or initials (typed or drawn).
- **Edit:** text boxes, pictures, watermarks, page numbers, headers and footers, document properties.
- **Organize pages:** rotate, move, delete, insert, extract and split.
- **Combine** PDFs and pictures; **create** PDFs from pictures, text, the clipboard or blank pages.
- **Export** to PNG, JPEG or text; **compress**; **protect** with a password; **redact**; remove hidden information.
- **Scan & OCR** with the text recognition built into Windows, including Make searchable.
- **Read aloud** with Windows voices, and **print**.
- **Undo** everything until you save. Light and dark mode, with pages kept white like paper in both.

Six built-in sample documents show the viewer without opening a file. Any of them can be turned into a PDF copy to try the tools on.

## Planned

- Edit the text already in a PDF, with reflow and matching fonts
- Export to Word, Excel and PowerPoint (and the Hawk suite apps)
- Fill in interactive form fields, request signatures from others, certificate signatures
- Compare files, measure, translate, accessibility check
- Scan from a scanner, attachments and layers panels

## Run it

- **Installer:** `PaperHawk-<version>-Setup.exe` from Releases (or through the Bytehawk Studio Launcher).
- **From source:** install the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0), then double-click `run.bat`.
- **Build the exe, zip and installer:** `.\build.ps1` (needs Inno Setup 6: `winget install JRSoftware.InnoSetup`).

## Project layout

| Path | What |
|---|---|
| `src/PaperHawk.Desktop` | WPF (.NET 8) app |
| `src/PaperHawk.Desktop/Models/SampleDocs.cs` | the built-in sample documents, described as blocks (headings, tables, form fields…) with their comments |
| `src/PaperHawk.Desktop/Models/ModuleCatalog.cs` | every sidebar section and its planned features |
| `src/PaperHawk.Desktop/Views/ViewerView.cs` | the PDF viewer |
| `src/PaperHawk.Desktop/Views/PageRenderer.cs` | draws a page: a sample page from its blocks, or a real page as a picture from pdfium |
| `src/PaperHawk.Desktop/Services/PdfEngine.cs` | pdfium (called directly): page sizes, drawing, text, unlocking |
| `src/PaperHawk.Desktop/Services/PdfOps.cs` | every change to a PDF (PDFsharp): pages, comments, drawing, passwords, compression |
| `src/PaperHawk.Desktop/Services/PdfSession.cs` | an open PDF: undo, redo, saving |
| `tools/make_icon.py` | draws the app icon |
| `tools/make_icon_font.py` | builds the icon font from Fluent UI System Icons (MIT) |
| `installer/PaperHawk.iss` | Inno Setup installer |

Releasing: bump `<Version>` in the .csproj and push to `main`; CI builds, self-tests, test-installs and publishes the GitHub Release.

© 2026 Bytehawk Studio. MIT License.

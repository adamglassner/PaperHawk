# Changelog

## 0.2.0 (2026-12-06)

PaperHawk now works with your own PDFs. pdfium draws the pages and reads their text, and PDFsharp makes the changes, so everything below works on real files.

- **Open your own PDFs** with Open file (Ctrl+O), by dropping them on the window, from Explorer ("Open with", or double-click once PaperHawk is the default app) or from the recent files list. PDFs with a password ask for it. Documents reopen on the page where you left off.
- **Viewer:** pages are drawn as they come into view, sharp at every zoom level. Bookmarks come from the PDF, and the properties panel shows its real details.
- **Find** (Ctrl+F): every match is highlighted, with a list of results; F3 and Shift+F3 jump between them.
- **Select and copy text:** drag, double-click a word or press Ctrl+A. A small bar offers Copy, Highlight, Underline, Strike through, Comment and Read aloud.
- **Comments:** sticky notes, highlights, underlines, strike-throughs, drawings and boxes are saved in the PDF as standard comments, so other PDF apps show them too. You can edit and delete comments, including ones made in other apps.
- **Fill & Sign:** add text, the date, check marks, X marks, your signature and your initials anywhere on a page. You can type a signature (in a handwriting font) or draw it, and PaperHawk saves it for next time.
- **Edit PDF:** add text boxes, pictures, watermarks, page numbers and headers and footers, and change the document properties.
- **Organize pages:** select pages, then rotate, move, delete, insert blank pages or pages from other files, save the selected pages as a new PDF, or split the PDF into parts.
- **Combine files:** merge PDFs and pictures into one PDF, in any order.
- **Create PDF** from pictures, a text file, the clipboard or blank pages.
- **Export** pages as PNG or JPEG pictures (72, 150 or 300 DPI), or the text as a .txt file.
- **Compress:** a lossless rewrite, or turn the pages into pictures for the smallest files.
- **Protect:** add a password, with or without permission to print, copy, edit or comment. Remove a password. Remove hidden information (document details, comments).
- **Redact:** black out areas for good. Pages with redactions become pictures, so the text under the boxes is gone.
- **Scan & OCR:** recognize the text in scans with the OCR built into Windows. After that, Find, copy and read aloud work on the scan, and Make searchable saves the text into the PDF.
- **Read aloud** a page or the selected text with the voices built into Windows.
- **Print** (Ctrl+P), with page ranges.
- **Undo and redo** every change (Ctrl+Z, Ctrl+Y) until you save. Save (Ctrl+S) or Save as (Ctrl+Shift+S). PaperHawk asks before closing if there are unsaved changes.
- **Settings:** theme, default zoom and layout, reopen on the last page, thumbnails, your name for comments, Fill & Sign text size, and how to make PaperHawk the default PDF app.
- The installer adds PaperHawk to "Open with" for PDF files.
- Sample documents can be turned into a PDF copy, so every tool can be tried on them.
- New dialog boxes in the Hawkline style.

Still coming: editing the text already in a PDF, exporting to Word, Excel and PowerPoint, filling in interactive form fields, requesting signatures from others, certificate signatures, comparing files, scanning from a scanner, and the macOS version.

## 0.1.0 (2026-11-25)

First preview: the PaperHawk shell in Bytehawk's Hawkline style.

- Hawkline sidebar: Open file, search, Home, Viewer, Files, All tools, Edit PDF, Fill & Sign, Organize pages, Combine files, Export PDF, Create PDF, Protect, Scan & OCR, a list of recent documents, light/dark mode and Settings.
- Viewer: an Acrobat-style reader with a toolbar, page thumbnails and bookmarks on the left, comments and document properties on the right, and floating page and zoom controls. Page through, jump to a page, zoom (25% to 400%, fit width, fit page, Ctrl+mouse wheel), one or two pages side by side, rotate the view, and drag around with the hand tool.
- Comments: highlights and sticky notes on the pages, listed in the comments panel. Click one on either side to jump to it.
- Files: every document with filters for recent, starred, shared, waiting for signature, forms and scans.
- All tools: every planned tool, grouped like Acrobat's tool center.
- Home: documents to continue reading, things waiting for you, recent comments and tools.
- Six sample documents (a report, a lease waiting for signatures, a form, a guide, an invoice and a scanned receipt). Opening your own PDFs, editing, signing and the other tools are marked coming soon.

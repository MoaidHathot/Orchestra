# Orchestra / Handoff

Two equal rails, one turned through 180°. Each has a small stepped end; the gap between them makes the **O**. It is a handoff between steps. Keep the gap open. The silhouette should still work in one ink and at 16 pixels.

![Orchestra Handoff app mark](../../src/Orchestra.Portal/portal/public/icons/orchestra.svg)

## The console

| Token | Color | Job |
|---|---|---|
| Carbon | `#1B1C22` | Navigation and the native Windows caption. The canvas is a shade darker (`#141519`). |
| Paper | `#F3F1EA` | Primary text. Use muted text for supporting details, not for the workflow name. |
| Citron | `#D5EF83` | The lead rail and a view’s primary action. Put dark text on a filled citron button. |
| Iris | `#B7ADFF` | The returning rail, selections, focus, and progress. |

Use the system sans for names and actions. Use mono sparingly for counts, versions and IDs. Group related controls; a visible **Run** action should not compete with the workflow name. States have text in addition to color. Use mint for success, amber for attention, and coral for failure. Preserve native window controls and system high contrast; respect reduced motion.

## Voice

- A **workflow** is a definition; a **run** is one execution. “Enabled” does not mean “running.” Keep API, file and CLI identifiers verbatim where users need them.
- Name the action: **Add workflow**, **Clear filters**, **Stop Orchestra and close**. Put the consequence in the same dialog as a destructive action.
- A little personality belongs in low-stakes moments: **“Give the busywork a workflow.”** On an empty Running filter: **“Nothing running.”** In an error or approval, say what happened and what the operator can do. No jokes there.

## Assets and previews

Edit `src/Orchestra.Portal/portal/public/icons/orchestra.svg`, then run `node scripts/render-brand-icons.mjs <playwright-module-directory>`. The Windows ICO includes native small sizes; the macOS ICNS includes standard and Retina representations. The PWA has separate rounded and full-bleed maskable assets. The mark fits inside the maskable safe circle.

After building the SPA, `node scripts/preview-handoff.mjs <playwright-module-directory> <output-directory> [wwwroot]` renders the identity sheet and real dashboard at desktop and phone sizes with fictional local data. Both scripts can use the Node module included with the repository’s Microsoft.Playwright test package (`.playwright/package`); neither is a runtime dependency.

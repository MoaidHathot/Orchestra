import React from 'react';

export const Icons = {
  Settings: (): React.JSX.Element => (
    <svg width="16" height="16" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" aria-hidden="true">
      <path d="M2 5h4m4 0h4M2 11h7m4 0h1" /><circle cx="8" cy="5" r="2" /><circle cx="11" cy="11" r="2" />
    </svg>
  ),
  Search: (): React.JSX.Element => (
    <svg width="14" height="14" viewBox="0 0 16 16" fill="currentColor">
      <path d="M11.5 7a4.5 4.5 0 1 1-9 0 4.5 4.5 0 0 1 9 0Zm-.82 4.74a6 6 0 1 1 1.06-1.06l3.04 3.04-1.06 1.06-3.04-3.04Z" />
    </svg>
  ),
  Play: (): React.JSX.Element => (
    <svg width="12" height="12" viewBox="0 0 16 16" fill="currentColor">
      <path d="M4 2l10 6-10 6V2z" />
    </svg>
  ),
  Eye: (): React.JSX.Element => (
    <svg width="12" height="12" viewBox="0 0 16 16" fill="currentColor">
      <path d="M8 3c-3.5 0-6.5 2.5-7.5 5 1 2.5 4 5 7.5 5s6.5-2.5 7.5-5c-1-2.5-4-5-7.5-5zm0 8a3 3 0 1 1 0-6 3 3 0 0 1 0 6z" />
    </svg>
  ),
  History: (): React.JSX.Element => (
    <svg width="12" height="12" viewBox="0 0 16 16" fill="currentColor">
      <path d="M8 1a7 7 0 1 0 0 14A7 7 0 0 0 8 1zm0 12.5a5.5 5.5 0 1 1 0-11 5.5 5.5 0 0 1 0 11zM8.5 4v4l3 1.5-.5 1-3.5-1.75V4h1z" />
    </svg>
  ),
  Plus: (): React.JSX.Element => (
    <svg width="12" height="12" viewBox="0 0 16 16" fill="currentColor">
      <path d="M8 2v12M2 8h12" stroke="currentColor" strokeWidth="2" fill="none" />
    </svg>
  ),
  X: (): React.JSX.Element => (
    <svg width="16" height="16" viewBox="0 0 16 16" fill="currentColor">
      <path d="M4 4l8 8M12 4l-8 8" stroke="currentColor" strokeWidth="2" />
    </svg>
  ),
  Check: (): React.JSX.Element => (
    <svg width="12" height="12" viewBox="0 0 16 16" fill="currentColor">
      <path d="M13.5 4l-7 7L3 7.5" stroke="currentColor" strokeWidth="2" fill="none" />
    </svg>
  ),
  Folder: (): React.JSX.Element => (
    <svg width="14" height="14" viewBox="0 0 16 16" fill="currentColor">
      <path d="M1 3.5A1.5 1.5 0 0 1 2.5 2h3.172a1.5 1.5 0 0 1 1.06.44l.672.672a1.5 1.5 0 0 0 1.06.44H13.5A1.5 1.5 0 0 1 15 5v7a1.5 1.5 0 0 1-1.5 1.5h-11A1.5 1.5 0 0 1 1 12V3.5z" />
    </svg>
  ),
  File: (): React.JSX.Element => (
    <svg width="14" height="14" viewBox="0 0 16 16" fill="currentColor">
      <path d="M4 1h5l4 4v9a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1V2a1 1 0 0 1 1-1z" />
    </svg>
  ),
  Clock: (): React.JSX.Element => (
    <svg width="12" height="12" viewBox="0 0 16 16" fill="currentColor">
      <path d="M8 1a7 7 0 1 0 0 14A7 7 0 0 0 8 1zm-.5 3.5v4l3 1.5-.5 1-3.5-1.75V4.5h1z" />
    </svg>
  ),
  Steps: (): React.JSX.Element => (
    <svg width="12" height="12" viewBox="0 0 16 16" fill="currentColor">
      <path d="M2 3h12v2H2zM2 7h12v2H2zM2 11h12v2H2z" />
    </svg>
  ),
  Workflow: (): React.JSX.Element => (
    <svg width="16" height="16" viewBox="0 0 16 16" fill="currentColor">
      <path d="M6 2h4v4H6zM1 10h4v4H1zM11 10h4v4h-4zM8 6v4M3 10V8h10v2" />
    </svg>
  ),
  Tool: (): React.JSX.Element => (
    <svg width="12" height="12" viewBox="0 0 16 16" fill="currentColor">
      <path d="M14.7 5.7l-2.8 2.8-.9-.9-2.8 2.8L4 6.2 1.3 8.9.4 8 3.2 5.2l1.2 1.2 2.8-2.8-.9-.9L9.1.9a3.2 3.2 0 0 1 4.5 0l1.1 1.1a3.2 3.2 0 0 1 0 4.5l.9.2-1 1z" />
    </svg>
  ),
  Terminal: (): React.JSX.Element => (
    <svg width="14" height="14" viewBox="0 0 16 16" fill="currentColor">
      <path d="M0 2.75C0 1.784.784 1 1.75 1h12.5c.966 0 1.75.784 1.75 1.75v10.5A1.75 1.75 0 0 1 14.25 15H1.75A1.75 1.75 0 0 1 0 13.25Zm1.75-.25a.25.25 0 0 0-.25.25v10.5c0 .138.112.25.25.25h12.5a.25.25 0 0 0 .25-.25V2.75a.25.25 0 0 0-.25-.25ZM7.25 8a.749.749 0 0 1-.22.53l-2.25 2.25a.749.749 0 1 1-1.06-1.06L5.44 8 3.72 6.28a.749.749 0 1 1 1.06-1.06l2.25 2.25c.141.14.22.331.22.53Zm1.5 1.5h3a.75.75 0 0 1 0 1.5h-3a.75.75 0 0 1 0-1.5Z" />
    </svg>
  ),
  Activity: (): React.JSX.Element => (
    <svg width="14" height="14" viewBox="0 0 16 16" fill="currentColor">
      <path d="M6 2a.75.75 0 0 1 .696.471L10 10.731l1.304-3.26A.751.751 0 0 1 12 7h3.25a.75.75 0 0 1 0 1.5h-2.742l-1.812 4.528a.751.751 0 0 1-1.392 0L6 4.77 4.696 8.029A.75.75 0 0 1 4 8.5H.75a.75.75 0 0 1 0-1.5h2.742l1.812-4.528A.751.751 0 0 1 6 2Z" />
    </svg>
  ),
  Spinner: (): React.JSX.Element => (
    <svg width="14" height="14" viewBox="0 0 16 16" fill="currentColor" className="spin">
      <path d="M8 0a8 8 0 1 0 8 8h-2a6 6 0 1 1-6-6V0Z" />
    </svg>
  ),
  Warning: (): React.JSX.Element => (
    <svg width="14" height="14" viewBox="0 0 16 16" fill="currentColor" aria-hidden="true">
      <path d="M6.457 1.047c.659-1.234 2.427-1.234 3.086 0l6.082 11.378A1.75 1.75 0 0 1 14.082 15H1.918a1.75 1.75 0 0 1-1.543-2.575Zm1.763.707a.25.25 0 0 0-.44 0L1.698 13.132a.25.25 0 0 0 .22.368h12.164a.25.25 0 0 0 .22-.368Zm.53 3.996v2.5a.75.75 0 0 1-1.5 0v-2.5a.75.75 0 0 1 1.5 0ZM9 11a1 1 0 1 1-2 0 1 1 0 0 1 2 0Z" />
    </svg>
  ),
  Heart: (): React.JSX.Element => (
    <svg width="14" height="14" viewBox="0 0 16 16" fill="currentColor" aria-hidden="true">
      <path d="m8 14.25.345.666a.75.75 0 0 1-.69 0l-.008-.004-.018-.01a7.152 7.152 0 0 1-.31-.17 22.055 22.055 0 0 1-3.434-2.414C2.045 10.731 0 8.35 0 5.5 0 2.836 2.086 1 4.25 1 5.797 1 7.153 1.802 8 3.02 8.847 1.802 10.203 1 11.75 1 13.914 1 16 2.836 16 5.5c0 2.85-2.045 5.231-3.885 6.818a22.066 22.066 0 0 1-3.744 2.584l-.018.01-.006.003h-.002ZM4.25 2.5c-1.336 0-2.75 1.164-2.75 3 0 2.15 1.58 4.144 3.365 5.682A20.58 20.58 0 0 0 8 13.393a20.58 20.58 0 0 0 3.135-2.211C12.92 9.644 14.5 7.65 14.5 5.5c0-1.836-1.414-3-2.75-3-1.373 0-2.609.986-3.029 2.456a.749.749 0 0 1-1.442 0C6.859 3.486 5.623 2.5 4.25 2.5Z" />
    </svg>
  ),
  FileText: (): React.JSX.Element => (
    <svg width="14" height="14" viewBox="0 0 16 16" fill="currentColor" aria-hidden="true">
      <path d="M2 1.75C2 .784 2.784 0 3.75 0h6.586c.464 0 .909.184 1.237.513l2.914 2.914c.329.328.513.773.513 1.237v9.586A1.75 1.75 0 0 1 13.25 16h-9.5A1.75 1.75 0 0 1 2 14.25Zm1.75-.25a.25.25 0 0 0-.25.25v12.5c0 .138.112.25.25.25h9.5a.25.25 0 0 0 .25-.25V6h-2.75A1.75 1.75 0 0 1 9 4.25V1.5Zm6.75.062V4.25c0 .138.112.25.25.25h2.688l-.011-.013-2.914-2.914-.013-.011ZM5 8.75A.75.75 0 0 1 5.75 8h4.5a.75.75 0 0 1 0 1.5h-4.5A.75.75 0 0 1 5 8.75Zm0 2.5a.75.75 0 0 1 .75-.75h4.5a.75.75 0 0 1 0 1.5h-4.5a.75.75 0 0 1-.75-.75Z" />
    </svg>
  ),
  Copy: (): React.JSX.Element => (
    <svg width="14" height="14" viewBox="0 0 16 16" fill="currentColor">
      <path d="M0 6.75C0 5.784.784 5 1.75 5h1.5a.75.75 0 0 1 0 1.5h-1.5a.25.25 0 0 0-.25.25v7.5c0 .138.112.25.25.25h7.5a.25.25 0 0 0 .25-.25v-1.5a.75.75 0 0 1 1.5 0v1.5A1.75 1.75 0 0 1 9.25 16h-7.5A1.75 1.75 0 0 1 0 14.25ZM5 1.75C5 .784 5.784 0 6.75 0h7.5C15.216 0 16 .784 16 1.75v7.5A1.75 1.75 0 0 1 14.25 11h-7.5A1.75 1.75 0 0 1 5 9.25Zm1.75-.25a.25.25 0 0 0-.25.25v7.5c0 .138.112.25.25.25h7.5a.25.25 0 0 0 .25-.25v-7.5a.25.25 0 0 0-.25-.25Z" />
    </svg>
  ),
  Download: (): React.JSX.Element => (
    <svg width="14" height="14" viewBox="0 0 16 16" fill="currentColor">
      <path d="M2.75 14A1.75 1.75 0 0 1 1 12.25v-2.5a.75.75 0 0 1 1.5 0v2.5c0 .138.112.25.25.25h10.5a.25.25 0 0 0 .25-.25v-2.5a.75.75 0 0 1 1.5 0v2.5A1.75 1.75 0 0 1 13.25 14Zm-1.97-7.22a.749.749 0 0 1 0-1.06l5.25-5.25a.749.749 0 0 1 1.06 0l5.25 5.25a.749.749 0 1 1-1.06 1.06L8.5 4.06v6.19a.75.75 0 0 1-1.5 0V4.06L4.28 6.78a.749.749 0 0 1-1.06 0Z" />
    </svg>
  ),
  Lock: (): React.JSX.Element => (
    <svg width="14" height="14" viewBox="0 0 16 16" fill="currentColor">
      <path d="M4 4a4 4 0 0 1 8 0v2h.25c.966 0 1.75.784 1.75 1.75v5.5A1.75 1.75 0 0 1 12.25 15h-8.5A1.75 1.75 0 0 1 2 13.25v-5.5C2 6.784 2.784 6 3.75 6H4Zm8.25 3.5h-8.5a.25.25 0 0 0-.25.25v5.5c0 .138.112.25.25.25h8.5a.25.25 0 0 0 .25-.25v-5.5a.25.25 0 0 0-.25-.25ZM10.5 6V4a2.5 2.5 0 1 0-5 0v2Z" />
    </svg>
  ),
  Star: (): React.JSX.Element => (
    <svg width="14" height="14" viewBox="0 0 16 16" fill="currentColor">
      <path d="M8 .25a.75.75 0 0 1 .673.418l1.882 3.815 4.21.612a.75.75 0 0 1 .416 1.279l-3.046 2.97.719 4.192a.751.751 0 0 1-1.088.791L8 12.347l-3.766 1.98a.75.75 0 0 1-1.088-.79l.72-4.194L.818 6.374a.75.75 0 0 1 .416-1.28l4.21-.611L7.327.668A.75.75 0 0 1 8 .25Z" />
    </svg>
  ),
  Sparkles: (): React.JSX.Element => (
    <svg width="14" height="14" viewBox="0 0 16 16" fill="currentColor">
      <path d="M7.53 1.282a.5.5 0 0 1 .94 0l.478 1.306a7.5 7.5 0 0 0 4.464 4.464l1.305.478a.5.5 0 0 1 0 .94l-1.305.478a7.5 7.5 0 0 0-4.464 4.464l-.478 1.306a.5.5 0 0 1-.94 0l-.478-1.306a7.5 7.5 0 0 0-4.464-4.464L1.282 8.47a.5.5 0 0 1 0-.94l1.306-.478a7.5 7.5 0 0 0 4.464-4.464Z" />
    </svg>
  ),
  Mail: (): React.JSX.Element => (
    <svg width="12" height="12" viewBox="0 0 16 16" fill="currentColor">
      <path d="M1.75 2h12.5c.966 0 1.75.784 1.75 1.75v8.5A1.75 1.75 0 0 1 14.25 14H1.75A1.75 1.75 0 0 1 0 12.25v-8.5C0 2.784.784 2 1.75 2ZM1.5 12.251c0 .138.112.25.25.25h12.5a.25.25 0 0 0 .25-.25V5.809L8.38 9.397a.75.75 0 0 1-.76 0L1.5 5.809v6.442Zm13-8.181v-.32a.25.25 0 0 0-.25-.25H1.75a.25.25 0 0 0-.25.25v.32L8 7.88l6.5-3.81Z" />
    </svg>
  ),
  Menu: (): React.JSX.Element => (
    <svg width="18" height="18" viewBox="0 0 16 16" fill="currentColor">
      <path d="M1 2.75A.75.75 0 0 1 1.75 2h12.5a.75.75 0 0 1 0 1.5H1.75A.75.75 0 0 1 1 2.75Zm0 5A.75.75 0 0 1 1.75 7h12.5a.75.75 0 0 1 0 1.5H1.75A.75.75 0 0 1 1 7.75ZM1.75 12h12.5a.75.75 0 0 1 0 1.5H1.75a.75.75 0 0 1 0-1.5Z" />
    </svg>
  ),
  AlertCircle: (props?: React.SVGProps<SVGSVGElement>): React.JSX.Element => (
    <svg width="14" height="14" viewBox="0 0 16 16" fill="currentColor" {...props}>
      <path d="M8 1.5a6.5 6.5 0 1 0 0 13 6.5 6.5 0 0 0 0-13ZM0 8a8 8 0 1 1 16 0A8 8 0 0 1 0 8Zm8-3.5a.75.75 0 0 1 .75.75v3.5a.75.75 0 0 1-1.5 0v-3.5A.75.75 0 0 1 8 4.5ZM8 12a1 1 0 1 1 0-2 1 1 0 0 1 0 2Z" />
    </svg>
  ),
  Ban: (): React.JSX.Element => (
    <svg width="14" height="14" viewBox="0 0 16 16" fill="currentColor">
      <path d="M3.05 3.05a7 7 0 0 0 9.9 9.9L3.05 3.05Zm1.41-1.41 9.9 9.9a7 7 0 0 0-9.9-9.9ZM0 8a8 8 0 1 1 16 0A8 8 0 0 1 0 8Z" />
    </svg>
  ),
  SkipForward: (): React.JSX.Element => (
    <svg width="12" height="12" viewBox="0 0 16 16" fill="currentColor">
      <path d="M2 2l8 6-8 6V2z" />
      <path d="M12 2v12" stroke="currentColor" strokeWidth="2" />
    </svg>
  ),
  Filter: (): React.JSX.Element => (
    <svg width="12" height="12" viewBox="0 0 16 16" fill="currentColor">
      <path d="M.75 3h14.5a.75.75 0 0 1 0 1.5H.75a.75.75 0 0 1 0-1.5ZM3 7.25h10a.75.75 0 0 1 0 1.5H3a.75.75 0 0 1 0-1.5Zm2.75 4.25h4.5a.75.75 0 0 1 0 1.5h-4.5a.75.75 0 0 1 0-1.5Z" />
    </svg>
  ),
  Tag: (): React.JSX.Element => (
    <svg width="12" height="12" viewBox="0 0 16 16" fill="currentColor">
      <path d="M1 7.775V2.75C1 1.784 1.784 1 2.75 1h5.025c.464 0 .91.184 1.238.513l6.25 6.25a1.75 1.75 0 0 1 0 2.474l-5.026 5.026a1.75 1.75 0 0 1-2.474 0l-6.25-6.25A1.752 1.752 0 0 1 1 7.775ZM6 5a1 1 0 1 0-2 0 1 1 0 0 0 2 0Z" />
    </svg>
  ),
  Shield: (): React.JSX.Element => (
    <svg width="12" height="12" viewBox="0 0 16 16" fill="currentColor">
      <path d="M7.467.133a1.748 1.748 0 0 1 1.066 0l5.25 1.68A1.75 1.75 0 0 1 15 3.48V7c0 1.566-.32 3.182-1.303 4.682-.983 1.498-2.585 2.813-5.032 3.855a1.697 1.697 0 0 1-1.33 0c-2.447-1.042-4.049-2.357-5.032-3.855C1.32 10.182 1 8.566 1 7V3.48a1.75 1.75 0 0 1 1.217-1.667Zm.61 1.429a.25.25 0 0 0-.153 0l-5.25 1.68a.25.25 0 0 0-.174.238V7c0 1.358.275 2.666 1.057 3.86.784 1.194 2.121 2.34 4.366 3.297a.2.2 0 0 0 .154 0c2.245-.956 3.582-2.104 4.366-3.298C13.225 9.666 13.5 8.36 13.5 7V3.48a.251.251 0 0 0-.174-.237l-5.25-1.68Z" />
    </svg>
  ),
  Calendar: (): React.JSX.Element => (
    <svg width="12" height="12" viewBox="0 0 16 16" fill="currentColor">
      <path d="M4.75 0a.75.75 0 0 1 .75.75V2h5V.75a.75.75 0 0 1 1.5 0V2h1.25c.966 0 1.75.784 1.75 1.75v10.5A1.75 1.75 0 0 1 13.25 16H2.75A1.75 1.75 0 0 1 1 14.25V3.75C1 2.784 1.784 2 2.75 2H4V.75A.75.75 0 0 1 4.75 0ZM2.5 7.5v6.75c0 .138.112.25.25.25h10.5a.25.25 0 0 0 .25-.25V7.5Zm10.75-4H2.75a.25.25 0 0 0-.25.25V6h11V3.75a.25.25 0 0 0-.25-.25Z" />
    </svg>
  ),
  Power: (): React.JSX.Element => (
    <svg width="12" height="12" viewBox="0 0 16 16" fill="currentColor">
      <path d="M7.25 1a.75.75 0 0 1 1.5 0v5a.75.75 0 0 1-1.5 0V1ZM4.114 3.367a.75.75 0 0 1-.248 1.032A5.517 5.517 0 0 0 2.5 8.5a5.5 5.5 0 1 0 11 0 5.517 5.517 0 0 0-1.366-4.101.75.75 0 1 1 1.284-.784A6.987 6.987 0 0 1 15 8.5a7 7 0 1 1-14 0A6.987 6.987 0 0 1 3.083 3.12a.75.75 0 0 1 1.031.248Z" />
    </svg>
  ),
  Pencil: (): React.JSX.Element => (
    <svg width="12" height="12" viewBox="0 0 16 16" fill="currentColor">
      <path d="M11.013 1.427a1.75 1.75 0 0 1 2.474 0l1.086 1.086a1.75 1.75 0 0 1 0 2.474l-8.61 8.61c-.21.21-.47.364-.756.445l-3.251.93a.75.75 0 0 1-.927-.928l.929-3.25c.081-.286.235-.547.445-.758l8.61-8.61Zm.176 4.823L9.75 4.81l-6.286 6.287a.253.253 0 0 0-.064.108l-.558 1.953 1.953-.558a.253.253 0 0 0 .108-.064Zm1.238-3.763a.25.25 0 0 0-.354 0L10.81 3.75l1.44 1.44 1.263-1.263a.25.25 0 0 0 0-.354Z" />
    </svg>
  ),
  Trash: (): React.JSX.Element => (
    <svg width="12" height="12" viewBox="0 0 16 16" fill="currentColor">
      <path d="M11 1.75V3h2.25a.75.75 0 0 1 0 1.5H2.75a.75.75 0 0 1 0-1.5H5V1.75C5 .784 5.784 0 6.75 0h2.5C10.216 0 11 .784 11 1.75ZM4.496 6.675l.66 6.6a.25.25 0 0 0 .249.225h5.19a.25.25 0 0 0 .249-.225l.66-6.6a.75.75 0 0 1 1.492.15l-.66 6.6A1.748 1.748 0 0 1 10.595 15h-5.19a1.75 1.75 0 0 1-1.741-1.575l-.66-6.6a.75.75 0 1 1 1.492-.15ZM6.5 1.75V3h3V1.75a.25.25 0 0 0-.25-.25h-2.5a.25.25 0 0 0-.25.25Z" />
    </svg>
  ),
  Upload: (): React.JSX.Element => (
    <svg width="14" height="14" viewBox="0 0 16 16" fill="currentColor">
      <path d="M2.75 14A1.75 1.75 0 0 1 1 12.25v-2.5a.75.75 0 0 1 1.5 0v2.5c0 .138.112.25.25.25h10.5a.25.25 0 0 0 .25-.25v-2.5a.75.75 0 0 1 1.5 0v2.5A1.75 1.75 0 0 1 13.25 14ZM7.25 1.75a.75.75 0 0 1 1.5 0v6.19l2.72-2.72a.749.749 0 1 1 1.06 1.06l-4 4a.749.749 0 0 1-1.06 0l-4-4a.749.749 0 1 1 1.06-1.06l2.72 2.72V1.75Z" transform="rotate(180 8 8)" />
    </svg>
  ),
  ZoomIn: (): React.JSX.Element => (
    <svg width="14" height="14" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round">
      <circle cx="7" cy="7" r="5" />
      <line x1="11.5" y1="11.5" x2="15" y2="15" />
      <line x1="5" y1="7" x2="9" y2="7" />
      <line x1="7" y1="5" x2="7" y2="9" />
    </svg>
  ),
  ZoomOut: (): React.JSX.Element => (
    <svg width="14" height="14" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round">
      <circle cx="7" cy="7" r="5" />
      <line x1="11.5" y1="11.5" x2="15" y2="15" />
      <line x1="5" y1="7" x2="9" y2="7" />
    </svg>
  ),
  ZoomReset: (): React.JSX.Element => (
    <svg width="14" height="14" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round">
      <circle cx="7" cy="7" r="5" />
      <line x1="11.5" y1="11.5" x2="15" y2="15" />
      <path d="M5.5 7.5L7 9L9 5.5" />
    </svg>
  ),
  Skill: (): React.JSX.Element => (
    <svg width="12" height="12" viewBox="0 0 16 16" fill="currentColor">
      <path d="M0 1.75A.75.75 0 0 1 .75 1h4.253c1.227 0 2.317.59 3 1.501A3.744 3.744 0 0 1 11.006 1h4.245a.75.75 0 0 1 .75.75v10.5a.75.75 0 0 1-.75.75h-4.507a2.25 2.25 0 0 0-1.591.659l-.622.621a.75.75 0 0 1-1.06 0l-.622-.621A2.25 2.25 0 0 0 5.258 13H.75a.75.75 0 0 1-.75-.75Zm7.251 10.324.004-5.073-.002-2.253A2.25 2.25 0 0 0 5.003 2.5H1.5v9h3.757a3.75 3.75 0 0 1 1.994.574ZM8.755 4.75l-.004 7.322a3.752 3.752 0 0 1 1.992-.572H14.5v-9h-3.495a2.25 2.25 0 0 0-2.25 2.25Z" />
    </svg>
  ),
  WifiOff: (props?: React.SVGProps<SVGSVGElement>): React.JSX.Element => (
    <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" {...props}>
      <line x1="1" y1="1" x2="23" y2="23" />
      <path d="M16.72 11.06A10.94 10.94 0 0 1 19 12.55" />
      <path d="M5 12.55a10.94 10.94 0 0 1 5.17-2.39" />
      <path d="M10.71 5.05A16 16 0 0 1 22.56 9" />
      <path d="M1.42 9a15.91 15.91 0 0 1 4.7-2.88" />
      <path d="M8.53 16.11a6 6 0 0 1 6.95 0" />
      <line x1="12" y1="20" x2="12.01" y2="20" />
    </svg>
  ),
  /** Person silhouette — used for the "manual" origin. */
  User: (): React.JSX.Element => (
    <svg width="12" height="12" viewBox="0 0 16 16" fill="currentColor">
      <path d="M8 8a3 3 0 1 0 0-6 3 3 0 0 0 0 6Zm-5 6.5C3 12 5 10 8 10s5 2 5 4.5V15H3v-.5Z" />
    </svg>
  ),
  /** Two arrows in a circle — used for the "loop" trigger origin. */
  Repeat: (): React.JSX.Element => (
    <svg width="12" height="12" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round">
      <polyline points="13,3 13,7 9,7" />
      <path d="M13 7A6 6 0 0 0 4 4" />
      <polyline points="3,13 3,9 7,9" />
      <path d="M3 9a6 6 0 0 0 9 3" />
    </svg>
  ),
  /** Lightning bolt — used for the "webhook" origin. */
  Zap: (): React.JSX.Element => (
    <svg width="12" height="12" viewBox="0 0 16 16" fill="currentColor">
      <path d="M9.5 1L2 9h5l-1.5 6 7.5-8h-5L9.5 1Z" />
    </svg>
  ),
  /** Curved arrow — used for the "retry" origin. */
  Refresh: (): React.JSX.Element => (
    <svg width="12" height="12" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round">
      <path d="M14 8a6 6 0 1 1-1.76-4.24" />
      <polyline points="14,2 14,5.5 10.5,5.5" />
    </svg>
  ),
  /** L-shape pointing down-and-right — used for the "child orchestration" origin. */
  CornerDownRight: (): React.JSX.Element => (
    <svg width="12" height="12" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round">
      <polyline points="9,11 13,8 9,5" />
      <path d="M3 3v3a2 2 0 0 0 2 2h8" />
    </svg>
  ),
  /** Circular help mark — used for the "unknown" origin fallback. */
  Help: (): React.JSX.Element => (
    <svg width="12" height="12" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round">
      <circle cx="8" cy="8" r="6.5" />
      <path d="M6 6a2 2 0 1 1 3.5 1.3c-.5.5-1.5.7-1.5 1.7" />
      <line x1="8" y1="11.5" x2="8.01" y2="11.5" />
    </svg>
  ),
  /** Raised hand — used for the "Waiting for Input" sidebar button + active-card chip. */
  Hand: (): React.JSX.Element => (
    <svg width="12" height="12" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round">
      <path d="M5 8.5V3.5a1 1 0 0 1 2 0V8" />
      <path d="M7 8V2.5a1 1 0 0 1 2 0V8" />
      <path d="M9 8V3a1 1 0 0 1 2 0v6" />
      <path d="M11 9V5.5a1 1 0 0 1 2 0v5.5a3.5 3.5 0 0 1-7 0v-1.5l-2.5-3a1.2 1.2 0 0 1 1.7-1.7L7 7" />
    </svg>
  ),
};

import type { RunOrigin } from './runFilters';

/** Maps a {@link RunOrigin} to the icon used to display it on a history row. */
export function getOriginIcon(origin: RunOrigin | undefined): React.JSX.Element {
  switch (origin) {
    case 'manual': return <Icons.User />;
    case 'scheduler': return <Icons.Clock />;
    case 'loop': return <Icons.Repeat />;
    case 'webhook': return <Icons.Zap />;
    case 'mcp': return <Icons.Sparkles />;
    case 'orchestration': return <Icons.CornerDownRight />;
    case 'retry': return <Icons.Refresh />;
    case 'resume': return <Icons.Play />;
    case 'unknown':
    default:
      return <Icons.Help />;
  }
}

export function getTriggerIcon(triggeredBy: string | undefined): React.JSX.Element {
  const kind = triggeredBy?.toLowerCase();
  if (kind?.startsWith('watcher:')) return <Icons.Eye />;
  switch (kind) {
    case 'manual':
      return <Icons.Play />;
    case 'scheduler':
      return <Icons.Clock />;
    case 'loop':
      return <Icons.Steps />;
    case 'webhook':
      return <Icons.Tool />;
    case 'watcher':
      return <Icons.Eye />;
    case 'email':
      return <Icons.Mail />;
    default:
      return <Icons.Play />;
  }
}

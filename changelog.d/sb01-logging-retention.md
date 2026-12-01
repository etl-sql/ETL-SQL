### Fixed

- **Log retention no longer stops at a locked file.** When one old log could not be deleted (still
  open by another process, or locked), the purge ended there and every later old log was kept, so
  logs piled up past their retention. Each file is now handled on its own (`LoggerService.cs`).

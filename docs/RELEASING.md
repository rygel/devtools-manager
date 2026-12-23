# Publishing DevTools Manager

1. Merge the reviewed changes and verify the Windows, Linux, and macOS package jobs.
2. Record user-facing changes in the changelog and set the application version for the release.
3. Create and push an annotated version tag from the verified release commit on main.
4. Wait for the tag's Build and package workflow. After all three package jobs pass, it publishes the release with those archives and the changelog.
5. Verify the release tag and the three published assets on GitHub.

Each archive has separate cli and desktop directories. Extract the entire archive before launching either application. The Linux and macOS package jobs start the packaged desktop and confirm that its main window opens.

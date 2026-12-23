# Publishing DevTools Manager

1. Merge the reviewed changes and verify the Windows, Linux, and macOS package jobs.
2. Record user-facing changes in the changelog and set the application version for the release.
3. Create and push an annotated version tag from the verified release commit on main.
4. Wait for the tag's Build and package workflow. Download the three platform archives from that run.
5. Check that the artifacts were built from the tag's commit, then publish the release with those archives and the changelog.

Each archive has separate cli and desktop directories. Extract the entire archive before launching either application. The Linux and macOS package jobs start the packaged desktop and confirm that its main window opens.

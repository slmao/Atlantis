# Spec 0158 Windows evidence

## Native input checkpoint

Windows at 96 DPI and 100% scaling. The original native capture shows the
selection rectangle over the embedded Bistro Runtime. The pointer target at its
edge is the Runtime child. Escape retires the rectangle and keeps the original
selection and edit history. Ordinary pick, Gizmo publication and orbit still
work afterwards. The checkpoint ran before the shared Runtime query was added.

- [Original native preview](s2-native-preview.png)
- [Checkpoint results](s2-native-checks.json)
- [Follow-up native smoke with the shared Runtime read](shared-selection-smoke.json)

The follow-up smoke used the imported Bistro scene for ordinary pick and orbit.
The movement acceptance uses a disposable hand-authored Bistro source.

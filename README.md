# Desktop Canvas

Desktop Canvas（DCA）は、Windowsの実アプリのウィンドウをひとつのキャンバスに載せて使う作業環境です。窓はそのまま操作でき、キャンバス全体をパン・ズームできます。

Desktop Canvas is an experimental Windows workspace for arranging and navigating native app windows on a pannable, zoomable canvas.

## 起動

.NET 10 SDK を入れた Windows x64 環境で、リポジトリのルートから次を実行します。

```powershell
dotnet publish .\native\DesktopCanvas.csproj -c Release -r win-x64 --self-contained true -o .\native\out\0.3.0-preview.38
.\Start-DCA.cmd
```

1. 最大化を解除したアプリの窓を用意し、DCAの選択画面でキャンバスに載せる窓を選びます。
2. キャンバスの余白を左ドラッグして移動、ホイールでズームします。窓の上からは左右のマウスボタンをほぼ同時に押してドラッグします。
3. 右下のミニマップから視点を移動できます。＋で窓を追加、家ボタンの右クリックでホームを保存、左クリックでホームへ戻ります。窓を最大化している間はミニマップが隠れ、元に戻すと再表示されます。
4. 右下の電源アイコンから終了します。窓を最大化したまま終了するには、通知領域の「終了して窓位置を復元」を選びます。通常終了時に、DCAは選んだ窓の配置を登録直前の状態へ戻します。

## プレビュー版の制限

- ズームは実ウィンドウの寸法を変えるため、文字やアプリ内部のUIはウィンドウと同じ比率では拡縮しません。
- 窓の最小・最大サイズや入力方法はアプリによって異なります。左右同時押しの前後に短い左クリックが押しっぱなしのようになる問題を調査中です。
- 既定の起動ではWindows標準のタスクバーを使用します。独自のステータスバーと全画面化は試作段階です。
- ダブルクリックで起きる応答停止に対処しました。隔離テストと実機での繰り返し操作で症状は再発しませんでした。複数の実アプリで最大化中にミニマップが隠れることを確認しました。最大化を解除したときの再表示は隔離テストで確認しています。別のPCでの動作は未確認です。

## 開発

`native` は .NET 10 / WinForms の本体です。`chrome-zoom-host` と `chrome-zoom-extension` は、特定のChromeタブの表示倍率を連動させる任意の実験機能です。通常起動は拡張の登録なしで使えます。

ビルド後、隔離デスクトップで自己テストを実行できます。

```powershell
$p = Start-Process -FilePath .\native\out\0.3.0-preview.38\DesktopCanvas.exe -ArgumentList '--self-test' -Wait -PassThru
$p.ExitCode
```

## 配布とライセンス

Windows x64向けの試用ZIPはGitHub Releasesから入手できます。解凍して DesktopCanvas.exe を起動します。

ソースは閲覧用として公開します。DCAのソースにはオープンソースライセンスを設定していません。同梱される.NETランタイムには、その配布ライセンスと通知文書が適用されます。

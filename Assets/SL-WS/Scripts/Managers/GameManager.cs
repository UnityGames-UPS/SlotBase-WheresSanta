using System.Collections;
using System.Collections.Generic;
using UnityEngine;

public class GameManager : MonoBehaviour
{
  [Header("References")]
  [SerializeField] internal SocketIOManager socketManager;
  [SerializeField] internal UIManager uiManager;
  [SerializeField] private PopupManager popupManager;
  [SerializeField] private SlotView slotView;
  [SerializeField] private FreeSpinPresenter freeSpinPresenter;
  [SerializeField] internal BonusManager bonusManager;

  [Header("Spin Settings")]
  [SerializeField] private float normalSpinDuration = 3.5f;
  [SerializeField] private float turboSpinDuration = 2.0f;
  [SerializeField] private float quickSpinCycleDuration = 0.8f;

  internal GameConfig gameConfig;
  internal PlayerData playerData;
  internal SpinResult lastResult;

  internal GameState currentState;
  internal SpinSpeed currentSpinSpeed;

  internal int currentBetIndex;
  internal double currentBetAmount;

  internal bool isAutoPlaying;
  internal int autoPlayTotalRounds;
  internal int autoPlayRemainingRounds;

  internal bool isInFreeSpins;
  internal bool isInBonus;
  internal int freeSpinsRemaining;
  internal int freeSpinsUsed;
  internal bool waitingForFreeSpinStart;

  /// <summary>
  /// The live round's bookkeeping — contributors, total spins, accumulated win. Null outside a
  /// round. The server sends only freeSpinsRemaining, so everything else the UI needs is
  /// tracked here. See <see cref="FreeSpinRound"/>.
  /// </summary>
  internal FreeSpinRound currentRound;

  /// <summary>
  /// Set the moment a trigger arrives in the spin payload and consumed once the win
  /// presentation is done. Held rather than acted on immediately because the trigger
  /// presentation must play AFTER the coin flights and the win lines, not instead of them.
  /// </summary>
  private FreeSpinRound pendingRound;
  internal bool IsFreeSpinsPending => pendingRound != null;
  internal bool pendingFreeSpinRetrigger;
  private SpinResult lastFreeSpinBackendResult;
  private bool isEndingFreeSpins;

  internal bool isInitialized;
  internal bool initializationFailed;

  private Coroutine spinCoroutine;
  internal bool balanceSyncedDuringSpin;
  private bool stopRequested;
  internal bool IsStopRequested => stopRequested;

  #region Initialization

  private void Start()
  {
    currentState = GameState.Initializing;
    currentSpinSpeed = SpinSpeed.Normal;
    waitingForFreeSpinStart = false;
    isInitialized = false;
    initializationFailed = false;
  }

  internal void OnInitDataReceived(GameConfig config, PlayerData player, List<List<int>> initialMatrix)
  {
    StopAllCoroutines();
    spinCoroutine = null;
    freeSpinPresenter?.CancelImmediate();
    slotView?.ClearStickyWilds();

    gameConfig = config;
    playerData = player ?? new PlayerData();
    if (!InitDataConverter.IsValidBalance(playerData.balance)) playerData.balance = 0;

    lastResult = null;
    balanceSyncedDuringSpin = false;
    stopRequested = false;
    isInFreeSpins = isInBonus = waitingForFreeSpinStart = pendingFreeSpinRetrigger = isEndingFreeSpins = false;
    freeSpinsRemaining = freeSpinsUsed = pendingBonusPickCount = pendingBonusGiftCount = 0;
    currentRound = pendingRound = null;
    lastFreeSpinBackendResult = null;
    isAutoPlaying = false;
    autoPlayTotalRounds = autoPlayRemainingRounds = 0;
    currentState = GameState.Idle;

    currentBetIndex = playerData.currentBetIndex;
    UpdateBetAmount();
    playerData.currentBetIndex = currentBetIndex;

    // if (initialMatrix != null && slotView != null)
    // {
    //     slotView.SetInitialMatrix(initialMatrix);
    // }

    // Seed the pig / jackpot meters from the init payload's live state. Done after
    // UpdateBetAmount, because the six jackpot payouts are multiplier x current bet.
    // if (pigMeters != null && gameConfig.features != null) pigMeters.SeedFromInit(gameConfig.features);

    isInitialized = true;
    uiManager?.OnGameInitialized();

    var gameState = gameConfig?.features?.gameState;
    int fsRemaining = gameState != null ? gameState.freeSpinsRemaining : (gameConfig?.features?.freeSpinsRemaining ?? 0);
    if (fsRemaining > 0)
    {
      int mult = (gameConfig?.features?.freeGames != null && gameConfig.features.freeGames.winMultiplier > 0)
          ? gameConfig.features.freeGames.winMultiplier : 3;
      isInFreeSpins = true;
      freeSpinsRemaining = fsRemaining;
      currentRound = FreeSpinRound.FromTrigger(fsRemaining, gameState != null ? gameState.totalFreeSpinsWin : 0, mult);
      currentRound.featureWins = currentRound.accumulatedWin;
      currentRound.triggerWin = 0;
      uiManager?.OnFreeSpinsStarted(fsRemaining);
      uiManager?.ShowFreeSpinDisplay(fsRemaining);
      if (uiManager != null && Application.isPlaying && uiManager.gameObject.activeInHierarchy)
        uiManager.StartCoroutine(uiManager.SwitchBackground(freeSpin: true));
      if (socketManager != null && socketManager.isConnected && gameObject.activeInHierarchy)
        StartCoroutine(DelayBeforeNextFreeSpin());
    }
  }

  #endregion

  #region Bet Management

  internal void IncreaseBet()
  {
    if (currentState != GameState.Idle || isAutoPlaying || isInFreeSpins || isInBonus ||
        waitingForFreeSpinStart || IsBonusPending() || IsFreeSpinsPending || isEndingFreeSpins) return;
    if (gameConfig == null || gameConfig.availableBets == null || gameConfig.availableBets.Count == 0) return;

    int maxIndex = gameConfig.availableBets.Count - 1;
    int nextIndex = currentBetIndex + 1;
    if (nextIndex > maxIndex)
    {
      nextIndex = 0;
    }

    if (nextIndex == maxIndex)
    {
      AudioManager.Instance?.PlayMaxBetReached();
    }
    else
    {
      AudioManager.Instance?.PlayBetPlusMinus();
    }

    SetBetIndex(nextIndex);
  }

  internal void DecreaseBet()
  {
    if (currentState != GameState.Idle || isAutoPlaying || isInFreeSpins || isInBonus ||
        waitingForFreeSpinStart || IsBonusPending() || IsFreeSpinsPending || isEndingFreeSpins) return;
    if (gameConfig == null || gameConfig.availableBets == null || gameConfig.availableBets.Count == 0) return;

    int maxIndex = gameConfig.availableBets.Count - 1;
    int nextIndex = currentBetIndex - 1;
    if (nextIndex < 0)
    {
      nextIndex = maxIndex;
    }

    if (nextIndex == maxIndex)
    {
      AudioManager.Instance?.PlayMaxBetReached();
    }
    else
    {
      AudioManager.Instance?.PlayBetPlusMinus();
    }

    SetBetIndex(nextIndex);
  }

  internal void SetBetIndex(int index)
  {
    currentBetIndex = index;
    UpdateBetAmount();
    uiManager.UpdateBetDisplay();


    if (slotView != null) slotView.OnBetChanged();
  }

  private void UpdateBetAmount()
  {
    int count = gameConfig?.availableBets?.Count ?? 0;
    currentBetIndex = count > 0 ? Mathf.Clamp(currentBetIndex, 0, count - 1) : 0;
    currentBetAmount = count > 0 ? gameConfig.availableBets[currentBetIndex] : 0;
  }

  #endregion

  #region Spin Control

  internal void RequestSpin()
  {
    if (waitingForFreeSpinStart || isInBonus || IsBonusPending() || IsFreeSpinsPending || isEndingFreeSpins) return;

    if (currentState != GameState.Idle) return;
    if (socketManager == null || !socketManager.isConnected || playerData == null) return;

    double totalPay = GetTotalPay();
    if (!isInFreeSpins && playerData.balance < totalPay)
    {
      if (popupManager != null)
      {
        popupManager.ShowInsufficientFundsError();
      }
      return;
    }

    StartSpin();
  }

  internal void RequestStop()
  {
    if (currentState != GameState.Spinning) return;
    if (isInFreeSpins) return;

    if (isAutoPlaying)
    {
      StopAutoPlay();
      return;
    }

    // The free-spin intro borrows this same button. Its popups are holding the reels open
    // artificially, so a press there has to cut the ANNOUNCEMENT as well as landing the reels
    // — otherwise the reels would stop and then keep spinning again to wait for the popups.
    // A no-op outside the intro.
    freeSpinPresenter?.RequestIntroStop();

    // Free spins stop exactly like a base spin: the player is watching the same reels and has
    // the same reason to want them down now.
    stopRequested = true;
    uiManager.DisableSpinButtonDuringStop();
  }

  private void StartSpin()
  {
    if (lastResult != null)
    {
      ProcessSpinResult();
    }

    lastResult = null;
    balanceSyncedDuringSpin = false;
    currentState = GameState.Spinning;
    stopRequested = false;
    pendingFreeSpinRetrigger = false;

    uiManager.OnSpinStarted();

    // The request goes out immediately so the network round-trip overlaps the reel
    // animation. SlotView.StartSpin is a coroutine now, so SpinRoutine drives it.
    socketManager.SendSpinRequest(currentBetIndex, isInFreeSpins);
    if (currentState != GameState.Spinning) return;

    if (spinCoroutine != null)
      StopCoroutine(spinCoroutine);
    spinCoroutine = StartCoroutine(SpinRoutine());
  }

  private IEnumerator SpinRoutine()
  {
    // Earliest moment the reels are allowed to settle, so a fast server never makes
    // the spin look like a stutter. The Stop button cuts this short.
    float minSpinEndTime = Time.time + GetSpinDuration();

    // 1. Spin up. Yields until every column has handed over to its infinite loop.
    if (slotView != null)
    {
      yield return StartCoroutine(slotView.StartSpin());
    }

    // 2. Wait for the server result (already requested in StartSpin).
    while (lastResult == null)
    {
      yield return null;
    }

    // 3. Write the result into the reel strips WHILE they are still looping. The
    //    cells are off-screen at this moment, so the stop tween simply parks the
    //    already-correct symbols at restY — nothing is snapped in at stop time.
    if (slotView != null && lastResult.resultMatrix != null)
    {
      slotView.PopulateResultMatrix(lastResult.resultMatrix);
    }    
    LatchFreeSpinTrigger();

    // 4. Cosmetic hold, interruptible by Stop.
    //
    //    IsIntroBlocking extends it indefinitely for the FIRST free spin: its reels keep
    //    looping under the black overlay while the per-pig intro popups play, for however
    //    long that takes. The intro's own Stop button clears the flag by way of stopRequested.
    while ((Time.time < minSpinEndTime || IsFreeSpinIntroHolding) && !stopRequested)
    {
      yield return null;
    }

    currentState = GameState.Stopping;

    if (slotView != null)
    {
      bool immediate = stopRequested || currentSpinSpeed == SpinSpeed.QuickSpin;
      bool turbo = currentSpinSpeed != SpinSpeed.Normal;

      yield return StartCoroutine(slotView.StopSpin(
          immediate,
          turbo,
          () => AudioManager.Instance?.PlayReelStop(),
          OnReelsStoppedComplete));
    }
    else
    {
      OnReelsStoppedComplete();
    }
  }

  private bool IsFreeSpinIntroHolding =>
      freeSpinPresenter != null && freeSpinPresenter.IsIntroBlocking;

  private void LatchFreeSpinTrigger()
  {
    if (lastResult == null) return;
    if (!isInFreeSpins && pendingRound != null) return;

    int spins = 0;
    var freeGamesCfg = gameConfig?.features?.freeGames;
    bool freeGamesEnabled = freeGamesCfg == null || freeGamesCfg.enabled;
    bool retriggerEnabled = freeGamesCfg == null || freeGamesCfg.retrigger;

    if (lastResult.scatter != null && lastResult.scatter.freeGamesTriggered)
    {
      if (!isInFreeSpins ? freeGamesEnabled : retriggerEnabled)
      {
        if (lastResult.scatter.spinsAwarded > 0)
          spins = lastResult.scatter.spinsAwarded;
        else if (!isInFreeSpins)
          spins = lastResult.serverSpinsRemaining;
        else if (currentRound != null)
          spins = Mathf.Max(0, lastResult.serverSpinsRemaining - Mathf.Max(0, currentRound.totalSpins - currentRound.spinsUsed - 1));

        if (spins <= 0 && freeGamesCfg != null)
          spins = isInFreeSpins && freeGamesCfg.retriggerSpins > 0 ? freeGamesCfg.retriggerSpins : freeGamesCfg.spinsAwarded;
      }
    }
    else if (!isInFreeSpins && freeGamesEnabled && lastResult.serverSpinsRemaining > 0)
    {
      spins = lastResult.serverSpinsRemaining;
    }
    else if (isInFreeSpins && retriggerEnabled && lastResult.scatter == null && currentRound != null)
    {
      int expectedRemainingWithoutRetrigger = Mathf.Max(0, currentRound.totalSpins - currentRound.spinsUsed - 1);
      if (lastResult.serverSpinsRemaining > expectedRemainingWithoutRetrigger)
      {
        spins = lastResult.serverSpinsRemaining - expectedRemainingWithoutRetrigger;
      }
    }

    if (spins > 0)
    {
      if (isInFreeSpins)
      {
        if (currentRound != null)
        {
          pendingFreeSpinRetrigger = true;
          currentRound.AddSpins(spins);
          freeSpinsRemaining = lastResult.serverSpinsRemaining > 0 ? lastResult.serverSpinsRemaining : (freeSpinsRemaining + spins);
          uiManager.UpdateFreeSpinCount(freeSpinsRemaining, currentRound.totalSpins);
        }
      }
      else
      {
        int mult = (gameConfig?.features?.freeGames != null && gameConfig.features.freeGames.winMultiplier > 0)
            ? gameConfig.features.freeGames.winMultiplier : 3;
        double triggerWin = InitDataConverter.IsValidBalance(lastResult.gameWin) && lastResult.gameWin > 0
            ? lastResult.gameWin
            : (InitDataConverter.IsValidBalance(lastResult.winAmount) && lastResult.winAmount > 0
                ? lastResult.winAmount
                : (InitDataConverter.IsValidBalance(lastResult.baseLineWin) && lastResult.baseLineWin > 0
                    ? lastResult.baseLineWin
                    : 0));
        pendingRound = FreeSpinRound.FromTrigger(spins, triggerWin, mult);
      }
    }
  }


  private void OnReelsStoppedComplete()
  {
    if (lastResult != null)
    {
      double reelStopBalance = lastResult.playerData != null ? lastResult.playerData.balance : 0;

      playerData = new PlayerData
      {
        balance = reelStopBalance,
        currentBetIndex = lastResult.playerData != null ? lastResult.playerData.currentBetIndex : currentBetIndex
      };
    }

    // Fold this free spin into the round total BEFORE the HUD is updated below — the win field
    // reads currentRound.accumulatedWin, so doing it after (as ProcessSpinResult used to) left
    // the bottom bar showing the previous spin's total all the way through this one.
    if (isInFreeSpins && currentRound != null && lastResult != null)
    {
      currentRound.RecordSpin(lastResult.winAmount, lastResult.serverSpinsRemaining);
      uiManager.UpdateFreeSpinCount(lastResult.serverSpinsRemaining, currentRound.totalSpins);
    }

    // The HUD updates straight away and the state returns to Idle; the win presentation
    // plays out on top and does not gate that. SlotView fires OnWinAnimationComplete at the
    // end of its stage 1. Controls are the exception — see below.
    uiManager.OnSpinStopping(lastResult);
    uiManager.EnableControlsAfterWinAnimation();
    uiManager.OnSpinCompleted(lastResult);

    // A winning spin keeps its controls locked through the presentation. The win popup only
    // opens a couple of seconds in (winPresentationDelay plus one stage-1 pass), and handing
    // spin back in the meantime lets the player cut a popup they never saw. This has to come
    // AFTER OnSpinCompleted, which re-enables the spin button itself.
    //
    // The unlock is in ProcessSpecialFeaturesAfterWin rather than here, so it happens exactly
    // once whether or not a popup actually appears — a win with no popup would otherwise
    // stay locked forever.
    bool hasFeaturePending = pendingRound != null || IsBonusPending() || pendingFreeSpinRetrigger;
    if (lastResult != null && (lastResult.winAmount > 0 || hasFeaturePending))
      uiManager.DisableControlsDuringWinAnimation();

    currentState = GameState.Idle;

    if (lastResult != null && lastResult.winLines != null && lastResult.winLines.Count > 0)
    {
      slotView.ShowWinLineAnimation(lastResult.winLines, OnWinAnimationComplete);
    }
    else if (lastResult != null && lastResult.winAmount > 0 && slotView != null)
    {
      // No lines but still a win (a jackpot award, the trigger's 1x stake): popup only.
      slotView.ShowWinPopupOnly(lastResult.winAmount, OnWinAnimationComplete);
    }
    else
    {
      OnWinAnimationComplete();
    }
  }

  private void OnWinAnimationComplete()
  {
    StartCoroutine(ProcessSpecialFeaturesAfterWin());
  }

  private IEnumerator ProcessSpecialFeaturesAfterWin()
  {
    // Wait for special win popup to finish before starting special features
    while (uiManager.IsSpecialWinActive)
    {
      yield return null;
    }

    // The free-spin trigger presentation lands here, after the coin flights and the whole win
    // presentation have played. It does NOT fall through to ResumeAfterSpecialFeature: the
    // presenter starts the first free spin itself, once the player has dismissed its popup.
    if (IsBonusPending())
    {
      if (isAutoPlaying) StopAutoPlay();
      uiManager.DisableControlsDuringWinAnimation();

      if (lastResult != null)
      {
        if (isInFreeSpins)
          lastFreeSpinBackendResult = lastResult;
        playerData = lastResult.playerData;
        uiManager.OnSpinCompleted(lastResult);
        lastResult = null;
      }
      uiManager.DisableControlsDuringWinAnimation();

      if (slotView != null)
      {
        float duration = (currentSpinSpeed != SpinSpeed.Normal) ? 1.5f : 2.0f;
        yield return slotView.PlayBonusTriggerAnimation(duration);
      }

      TriggerBonus();
      yield break;
    }

    if (isInFreeSpins && pendingFreeSpinRetrigger)
    {
      yield return StartCoroutine(PlayPendingFreeSpinRetrigger());
    }

    if (pendingRound != null)
    {
      var round = pendingRound;
      pendingRound = null;

      if (lastResult != null)
      {
        playerData = lastResult.playerData;
        uiManager.OnSpinCompleted(lastResult);
        lastResult = null;
      }
      uiManager.DisableControlsDuringWinAnimation();

      StartFreeSpins(round);
      yield break;
    }

    uiManager.EnableControlsAfterWinAnimation();
    ResumeAfterSpecialFeature();
  }

  private void ResumeAfterSpecialFeature()
  {
    if (isAutoPlaying || isInFreeSpins)
    {
      StartCoroutine(DelayBeforeNextRound());
    }
    else
    {
      ProcessSpinResult();
    }
  }

  private IEnumerator DelayBeforeNextRound()
  {
    float delayTime = currentSpinSpeed == SpinSpeed.QuickSpin ? 0.3f : 0.5f;
    yield return new WaitForSeconds(delayTime);

    // Wait for special win popup using the flag and active state
    while (uiManager.IsSpecialWinActive)
    {
      yield return null;
    }

    ProcessSpinResult();
  }

  private float GetSpinDuration()
  {
    return currentSpinSpeed switch
    {
      SpinSpeed.Normal => normalSpinDuration,
      SpinSpeed.Turbo => turboSpinDuration,
      SpinSpeed.QuickSpin => quickSpinCycleDuration,
      _ => normalSpinDuration
    };
  }

  internal void OnSpinResultReceived(SpinResult result)
  {
    if (result == null) return;
    lastResult = result;
    if (isInFreeSpins)
      lastFreeSpinBackendResult = result;
    balanceSyncedDuringSpin = false;

    // The server's remaining count is taken as soon as it lands, so the round-over check
    // never runs on a stale value.
    //
    // The DISPLAYED count is deliberately not touched here. It ticks in UIManager.OnSpinStarted
    // instead, as the next spin's reels start — updating it now would advance the number
    // partway through the spin the player is still watching.
    if (isInFreeSpins && result.serverSpinsRemaining >= 0)
    {
      bool retriggerAllowed = gameConfig?.features?.freeGames == null || gameConfig.features.freeGames.retrigger;
      freeSpinsRemaining = retriggerAllowed
          ? result.serverSpinsRemaining
          : Mathf.Min(result.serverSpinsRemaining, Mathf.Max(0, freeSpinsRemaining - 1));
      result.serverSpinsRemaining = freeSpinsRemaining;
      result.isRoundOver = freeSpinsRemaining <= 0;
      freeSpinsUsed = currentRound != null ? Mathf.Max(0, currentRound.totalSpins - freeSpinsRemaining) : 0;
    }

    if (result.giftsBonusActive && result.christmasGifts != null && result.christmasGifts.triggered)
    {
      pendingBonusPickCount = result.christmasGifts.pickCount;
      pendingBonusGiftCount = result.christmasGifts.giftCount;
    }
    else
    {
      pendingBonusPickCount = 0;
      pendingBonusGiftCount = 0;
    }
  }

  private void ProcessSpinResult()
  {
    if (lastResult == null)
      return;

    if (isInFreeSpins)
      lastFreeSpinBackendResult = lastResult;

    playerData = lastResult.playerData;

    uiManager.OnSpinCompleted(lastResult);

    // Extract server-authoritative values before nullifying lastResult. Only remaining and
    // isRoundOver are real — serverSpinsUsed and serverTotalRoundWin are not populated by the
    // converter for Rich Piggies, so the round's totals come from currentRound instead.
    int serverSpinsRemaining = lastResult.serverSpinsRemaining;
    bool isRoundOver = lastResult.isRoundOver;

    // Note: freeSpinsRemaining already updated in OnSpinResultReceived
    // Keeping this for safety in case OnSpinResultReceived wasn't called
    if (isInFreeSpins && freeSpinsRemaining != serverSpinsRemaining)
    {
      freeSpinsRemaining = serverSpinsRemaining;
    }


    // NOTE: the round's running total is folded in at REEL STOP (OnReelsStoppedComplete), not
    // here. This method runs after the win presentation, long after the HUD has already been
    // asked to show the new total — accumulating here left the bottom bar one spin behind for
    // the whole round.
    //
    // A free-spin TRIGGER is not handled here either: it is latched from
    // payload.triggeredFeatures while the reels are still spinning and presented after the win
    // animation, in ProcessSpecialFeaturesAfterWin.

    lastResult = null;

    if (isAutoPlaying && !isInFreeSpins)
    {
      if (autoPlayTotalRounds != -1)
      {
        autoPlayRemainingRounds--;
      }

      uiManager.UpdateAutoPlayCount();

      if (autoPlayTotalRounds != -1 && autoPlayRemainingRounds <= 0)
      {
        currentState = GameState.Idle;
        StopAutoPlay();
      }
      else
      {
        // Before requesting the next spin, verify the player can still afford it.
        // If not, stop autoplay (restores all UI) then show the popup.
        double totalPay = GetTotalPay();
        if (playerData.balance < totalPay)
        {
          currentState = GameState.Idle;
          StopAutoPlay();
          if (popupManager != null) popupManager.ShowInsufficientFundsError();
        }
        else
        {
          currentState = GameState.Idle;
          RequestSpin();
        }
      }
    }
    else if (isInFreeSpins)
    {
      // Free spin counter already updated in OnSpinResultReceived
      // No need to update again here

      if (isRoundOver || freeSpinsRemaining <= 0)
      {
        EndFreeSpins();
      }
      else
      {
        currentState = GameState.Idle;
        StartCoroutine(DelayBeforeNextFreeSpin());
      }
    }
    else
    {
      currentState = GameState.Idle;
    }
  }

  #endregion

  #region Spin Speed Control

  internal void SetSpinSpeed(SpinSpeed speed)
  {
    currentSpinSpeed = speed;
  }

  #endregion



  #region Auto Play

  internal void StartAutoPlay(int rounds)
  {
    if (isAutoPlaying || rounds == 0 || rounds < -1) return;
    if (isInBonus || IsBonusPending() || isInFreeSpins || waitingForFreeSpinStart || IsFreeSpinsPending || isEndingFreeSpins) return;
    if (currentState != GameState.Idle) return;
    if (playerData == null || socketManager == null || !socketManager.isConnected) return;

    // Check balance BEFORE locking any UI — if insufficient, show popup and bail.
    double totalPay = GetTotalPay();
    if (playerData.balance < totalPay)
    {
      if (popupManager != null) popupManager.ShowInsufficientFundsError();
      return;
    }

    isAutoPlaying = true;
    autoPlayTotalRounds = rounds;
    autoPlayRemainingRounds = rounds;

    uiManager.OnAutoPlayStarted();
    RequestSpin();
  }

  internal void StopAutoPlay()
  {
    isAutoPlaying = false;
    autoPlayRemainingRounds = 0;

    uiManager?.OnAutoPlayStopped();
  }

  // NOTE: autoplay is not resumed after a free-spin round. A trigger ends it outright (see
  // StartFreeSpins), so the suspend/restore pair the CNY template had has been removed rather
  // than left in place describing behaviour that no longer happens.

  #endregion

  #region Free Spins

  /// <summary>
  /// Enter a free-spin round and hand the screen to <see cref="FreeSpinPresenter"/>.
  ///
  /// The round does NOT start spinning here. waitingForFreeSpinStart blocks RequestSpin until
  /// the presenter's trigger popup is dismissed, at which point it calls
  /// <see cref="StartFirstFreeSpin"/> itself.
  /// </summary>
  private void StartFreeSpins(FreeSpinRound round)
  {
    currentRound = round;
    lastFreeSpinBackendResult = null;
    slotView?.ClearStickyWilds();

    isInFreeSpins = true;
    isEndingFreeSpins = false;
    freeSpinsRemaining = round.totalSpins;
    freeSpinsUsed = 0;
    waitingForFreeSpinStart = true;

    // A trigger ENDS autoplay outright rather than suspending it — the round takes the screen
    // over completely, and handing it back to an autoplay the player set up minutes ago is not
    // what they would expect. The CNY template's suspend/restore pair has been removed
    // entirely rather than left inert.
    if (isAutoPlaying) StopAutoPlay();

    uiManager.OnFreeSpinsStarted(round.totalSpins);

    currentState = GameState.Idle;

    if (freeSpinPresenter == null)
    {
      // Without the presenter there is no popup to dismiss, so nothing would ever clear
      // waitingForFreeSpinStart and the game would sit idle forever.
      Debug.LogError("[GameManager] A free-spin round triggered but freeSpinPresenter is not " +
                     "assigned — starting the round with no trigger presentation. Assign it " +
                     "in the Inspector.", this);
      StartFirstFreeSpin();
      return;
    }

    freeSpinPresenter.BeginTrigger(round);
  }

  /// <summary>
  /// Called by the presenter as its trigger popup closes. Starts the reels immediately — the
  /// intro popups play over the top of them, held open by IsIntroBlocking.
  /// </summary>
  internal void StartFirstFreeSpin()
  {
    waitingForFreeSpinStart = false;
    RequestSpin();
  }

  private IEnumerator DelayBeforeNextFreeSpin()
  {
    yield return new WaitForSeconds(0.3f);

    // Wait for special win popup if it's still active or pending
    while (uiManager.IsSpecialWinActive)
    {
      yield return null;
    }

    RequestSpin();
  }

  private void EndFreeSpins()
  {
    if (isEndingFreeSpins) return;
    isEndingFreeSpins = true;
    StartCoroutine(EndFreeSpinsRoutine());
  }

  /// <summary>
  /// Close the round out. isInFreeSpins is cleared only AFTER the outro finishes, so the HUD
  /// keeps its free-spin dressing — the counter, the accumulated win, the locked controls —
  /// right through the congratulations panel rather than snapping back behind it.
  /// </summary>
  private IEnumerator EndFreeSpinsRoutine()
  {
    if (currentRound != null && uiManager != null)
      uiManager.UpdateFreeSpinCount(0, currentRound.totalSpins);

    if (freeSpinPresenter != null && currentRound != null)
    {
      freeSpinPresenter.BeginOutro(currentRound, lastFreeSpinBackendResult);
      yield return freeSpinPresenter.WaitForCompletion();
    }

    slotView?.ClearStickyWilds();

    isInFreeSpins = false;
    freeSpinsRemaining = 0;

    double totalRoundWin = currentRound != null ? currentRound.accumulatedWin : 0;
    int totalSpinsUsed = currentRound != null ? currentRound.spinsUsed : 0;
    currentRound = null;
    lastFreeSpinBackendResult = null;

    uiManager.OnFreeSpinsEnded(totalRoundWin, totalSpinsUsed);

    currentState = GameState.Idle;
    isEndingFreeSpins = false;
  }

  #endregion

  #region Connection Events

  internal void OnSpinFailed()
  {
    if (spinCoroutine != null)
    {
      StopCoroutine(spinCoroutine);
      spinCoroutine = null;
    }
    lastResult = null;
    balanceSyncedDuringSpin = false;
    slotView?.ForceStopImmediately();
    currentState = GameState.Idle;
    uiManager?.EnableControlsAfterWinAnimation();
  }

  internal void OnDisconnected()
  {
    if (spinCoroutine != null)
    {
      StopCoroutine(spinCoroutine);
      spinCoroutine = null;
    }
    slotView?.ForceStopImmediately();

    if (isAutoPlaying)
    {
      StopAutoPlay();
    }

    currentState = GameState.Idle;
    // Note: The disconnection popup is shown by SocketIOManager.OnSocketDisconnected()
    // to avoid duplicates. GameManager only cleans up state here.
  }

  internal void ExitGame()
  {
    socketManager.CloseSocket();

  }

  #endregion

  #region Helper Methods

  internal double GetTotalPay()
  {
    // double divisor = (gameConfig != null && gameConfig.creditDivisor > 0) ? gameConfig.creditDivisor : 25;
    double divisor = (gameConfig != null && gameConfig.creditDivisor > 0) ? gameConfig.creditDivisor : (gameConfig != null && gameConfig.paylineCount > 0 ? gameConfig.paylineCount : 20);
    return currentBetAmount * divisor;
  }

  internal bool CanAffordBet()
  {
    double totalPay = GetTotalPay();
    return playerData.balance >= totalPay;
  }

  internal bool IsSpinning()
  {
    return currentState == GameState.Spinning || currentState == GameState.Stopping;
  }

  internal int CountScatterSymbols(List<List<int>> matrix)
  {
    if (matrix == null) return 0;
    int scatterId = (gameConfig != null && gameConfig.scatterSymbolId >= 0) ? gameConfig.scatterSymbolId : 1;
    int count = 0;

    foreach (var col in matrix)
    {
      if (col == null) continue;
      foreach (int sym in col)
      {
        if (sym == scatterId) count++;
      }
    }

    return count;
  }

  #region Bonus

  internal int pendingBonusPickCount;
  internal int pendingBonusGiftCount;

  internal bool IsBonusPending()
  {
    return bonusManager != null && pendingBonusPickCount > 0 && pendingBonusGiftCount > 0;
  }

  private void TriggerBonus()
  {
    if (isAutoPlaying) StopAutoPlay();
    isInBonus = true;
    AudioManager.Instance?.SetBonusActive(true);
    int picks = pendingBonusPickCount;
    int gifts = pendingBonusGiftCount;
    pendingBonusPickCount = 0;
    pendingBonusGiftCount = 0;

    uiManager.DisableControlsDuringWinAnimation();

    bonusManager.socketIOManager = socketManager;
    bonusManager.gameManager = this;
    bonusManager.uiManager = uiManager;
    bonusManager.InitializeBonusData(picks, gifts);
    bonusManager.StartBonus();
  }

  internal void OnBonusComplete()
  {
    if (!isInBonus) return;

    isInBonus = false;
    AudioManager.Instance?.SetBonusActive(false);
    currentState = GameState.Idle;

    if (isInFreeSpins)
    {
      if (currentRound != null && bonusManager != null)
      {
        currentRound.accumulatedWin += bonusManager.Totalwinamount;
        currentRound.featureWins += bonusManager.Totalwinamount;
        if (uiManager != null) uiManager.UpdateWinDisplay(currentRound.featureWins);
      }
      if (lastFreeSpinBackendResult != null && bonusManager != null && bonusManager.Totalwinamount > 0)
      {
        bool hasBackendSummary =
            (InitDataConverter.IsValidBalance(lastFreeSpinBackendResult.gameWin) && lastFreeSpinBackendResult.gameWin > 0) ||
            (InitDataConverter.IsValidBalance(lastFreeSpinBackendResult.featureWin) && lastFreeSpinBackendResult.featureWin > 0);
        if (hasBackendSummary)
        {
          lastFreeSpinBackendResult.featureWin += bonusManager.Totalwinamount;
          lastFreeSpinBackendResult.totalWin += bonusManager.Totalwinamount;
          lastFreeSpinBackendResult.grandTotalWin += bonusManager.Totalwinamount;
        }
      }
      uiManager?.SetSpinStopButtonStates(isSpinningState: false, isInteractable: false);

      StartCoroutine(ResumeFreeSpinsAfterBonus());
    }
    else
    {
      if (pendingRound != null)
      {
        uiManager?.UpdateBalanceDisplay(force: true);
        var round = pendingRound;
        pendingRound = null;
        StartFreeSpins(round);
        return;
      }
      if (bonusManager != null && uiManager != null)
      {
        uiManager.UpdateWinDisplay(bonusManager.Totalwinamount);
      }
      uiManager.EnableControlsAfterWinAnimation();
    }
  }

  private IEnumerator ResumeFreeSpinsAfterBonus()
  {
    if (isInFreeSpins && pendingFreeSpinRetrigger)
      yield return StartCoroutine(PlayPendingFreeSpinRetrigger());

    if (freeSpinsRemaining <= 0)
      EndFreeSpins();
    else
      StartCoroutine(DelayBeforeNextFreeSpin());
  }

  private IEnumerator PlayPendingFreeSpinRetrigger()
  {
    pendingFreeSpinRetrigger = false;
    if (slotView != null)
    {
      float duration = (currentSpinSpeed != SpinSpeed.Normal) ? 1.5f : 2.0f;
      yield return slotView.PlayScatterTriggerAnimation(duration);
    }
  }

  #endregion

  private bool ResultMatrixHasScatter(List<List<int>> matrix)
  {
    return CountScatterSymbols(matrix) > 0;
  }

  #endregion
}
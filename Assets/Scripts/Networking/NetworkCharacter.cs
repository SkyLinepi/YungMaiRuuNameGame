using UnityEngine;
using Unity.Netcode;

public class NetworkCharacter : NetworkBehaviour
{
    public NetworkVariable<ulong> ControllerId = new NetworkVariable<ulong>(ulong.MaxValue);

    public bool IsMine => IsSpawned && ControllerId.Value == NetworkManager.Singleton.LocalClientId;
}
